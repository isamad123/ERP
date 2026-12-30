using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// The payroll input of an approved claim, shared by the payroll route (S1.42: one input of the approved total at approval) and the <c>expense_payment</c> run (S1.62b: an input
/// per reimbursement component of the claim's categories, reserved for the run). The approved amounts are already in the claim's currency (S1.42's conversion at the company's rate
/// table, kept on each line); nothing is converted again here.
/// </summary>
internal static class ExpensePayrollInputs
{
    /// <summary>
    /// Whether a component may carry a reimbursement on <paramref name="day"/>: the company's, active and not deleted, with a version in force that is not statutory and that takes
    /// one-time amounts (or is entered by hand). Null when it may, else <see cref="ExpenseClaimService.NoComponent"/> or <see cref="ExpenseClaimService.ComponentNotAllowed"/>.
    /// </summary>
    public static async Task<string?> ComponentProblemAsync(HrmDbContext db, Guid companyId, Guid? componentId, DateOnly day, CancellationToken ct)
    {
        if (componentId is not { } id)
        {
            return ExpenseClaimService.NoComponent;
        }

        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.CompanyId == companyId && !c.IsDeleted && c.IsActive, ct).ConfigureAwait(false);
        if (component is null)
        {
            return ExpenseClaimService.NoComponent;
        }

        var version = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => v.ComponentId == id && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day))
            .OrderByDescending(v => v.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var statutory = version?.StatutoryFlags.RootElement.TryGetProperty(SnapshotVersion.StatutoryFlag, out var flag) == true && flag.ValueKind == JsonValueKind.True;
        return version is null || statutory || (!component.IsOneTimeAllowed && version.Method != "manual") ? ExpenseClaimService.ComponentNotAllowed : null;
    }

    private static readonly string[] FinalRunStates = ["locked", "paid", "posted", "closed"];

    /// <summary>The first day of a pay period.</summary>
    public static Task<DateOnly> StartOfAsync(HrmDbContext db, Guid periodId, CancellationToken ct) =>
        db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == periodId).Select(p => p.StartDate).FirstAsync(ct);

    /// <summary>
    /// The pay period a claim approved today is paid in through payroll: the first of the employee's pay group that is not closed and has no locked run, whose end is not before today. The employee has to
    /// be in a pay group and the group's currency has to be the claim's. The answer is the period, or the reason there is none. Also asked by benefit claims (G8); <paramref name="from"/>: the
    /// period a claim is moved out of (R-3539, R-3355): only one that begins later, or the same month of another pay group once the person has changed it. A claim moves on, never back (R-3904).
    /// </summary>
    public static async Task<(Guid? PeriodId, string? Problem)> NextPeriodAsync(HrmDbContext db, Guid employmentId, string currency, DateOnly today, CancellationToken ct, Guid? from = null)
    {
        var groupId = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today) && a.PayGroupId != null)
            .Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var group = groupId is null ? null : await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == groupId, ct).ConfigureAwait(false);
        if (group is null)
        {
            return (null, ExpenseClaimHandler.NoPayGroup);
        }

        if (!string.Equals(group.CurrencyCode.Trim(), currency.Trim(), StringComparison.Ordinal))
        {
            return (null, ExpenseClaimHandler.CurrencyMismatch);
        }

        var stood = from is null ? null : await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == from).Select(p => new { p.PayGroupId, p.StartDate }).FirstAsync(ct).ConfigureAwait(false);
        var earliest = stood is null ? DateOnly.MinValue : stood.PayGroupId == groupId ? stood.StartDate.AddDays(1) : stood.StartDate;
        var period = await db.Set<PayPeriod>().AsNoTracking()
            .Where(p => p.PayGroupId == groupId && p.StartDate >= earliest && p.Status != "closed" && p.EndDate >= today && !db.Set<PayRun>().Any(r => r.PayPeriodId == p.Id && r.Kind != Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary && FinalRunStates.Contains(r.Status)))
            .OrderBy(p => p.StartDate).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return period is null ? (null, ExpenseClaimHandler.NoOpenPeriod) : (period, null);
    }

    /// <summary>
    /// One payroll input of what the claim pays, for <see cref="NextPeriodAsync"/>; the claim's component must still be usable. The answer is the reason it cannot be written, or null.
    /// </summary>
    public static async Task<string?> WriteNextAsync(HrmDbContext db, ExpenseClaim claim, decimal amount, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var (periodId, problem) = await NextPeriodAsync(db, claim.EmploymentId, claim.CurrencyCode, today, ct).ConfigureAwait(false);
        if (periodId is not { } period)
        {
            return problem;
        }

        var componentId = await (from l in db.Set<ExpenseClaimLine>().AsNoTracking()
                                 join c in db.Set<ExpenseCategory>().AsNoTracking() on l.CategoryId equals c.Id
                                 where l.ClaimId == claim.Id
                                 orderby l.ExpenseDate, l.Id
                                 select c.ReimbursementComponentId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (componentId is null || !await db.Set<PayComponent>().AsNoTracking().AnyAsync(c => c.Id == componentId && !c.IsDeleted && c.IsActive, ct).ConfigureAwait(false))
        {
            return ExpenseClaimHandler.ComponentGone;
        }

        var input = New(claim, componentId.Value, period, amount, null, now, user);
        db.Add(input);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the input first: the claim refers to it
        claim.PayInputId = input.Id;
        claim.PayPeriodId = period;
        return null;
    }

    /// <summary>A pending input of a claim's approved amount for a component, for a period, optionally reserved for one run (<c>for_run_id</c>).</summary>
    public static PayInput New(ExpenseClaim claim, Guid componentId, Guid periodId, decimal amount, Guid? forRunId, DateTimeOffset now, Guid user) =>
        New(claim.CompanyId, claim.EmploymentId, claim.CurrencyCode, ExpenseEvents.PayInputSource, claim.Id, componentId, periodId, amount, forRunId, now, user);

    /// <summary>The same input for a claim of any source (<see cref="ClaimInputProvider.Sources"/>).</summary>
    public static PayInput New(Guid companyId, Guid employmentId, string currency, string sourceType, Guid claimId, Guid componentId, Guid periodId, decimal amount, Guid? forRunId, DateTimeOffset now, Guid user) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = companyId,
        EmploymentId = employmentId,
        PayPeriodId = periodId,
        ComponentId = componentId,
        Amount = PayRounding.Internal(amount),
        CurrencyCode = currency,
        SourceType = sourceType,
        SourceId = claimId,
        ForRunId = forRunId,
        Status = "pending",
        CreatedAt = now,
        CreatedBy = user,
        UpdatedAt = now,
        UpdatedBy = user,
        RowVersion = 1,
    };
}
