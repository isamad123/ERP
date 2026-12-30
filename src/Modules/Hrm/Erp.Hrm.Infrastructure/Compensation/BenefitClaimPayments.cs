using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>The payroll inputs of approved benefit claims (G8, CR-236; FR-HRM-CMP-05): read, reserved and used exactly as those of expense claims (<see cref="ClaimInputProvider"/>).</summary>
internal sealed class BenefitClaimInputProvider(HrmDbContext db, IClock clock, IServiceProvider services) : ClaimInputProvider(db, clock, services, ProviderCode, BenefitClaimEvents.PayInputSource)
{
    public const string ProviderCode = "benefit_claims";
}

/// <summary>
/// The payment of approved benefit claims (G8, CR-236; FR-HRM-CMP-05, FR-XM-27, FR-XM-32, R-3310, R-3314), the way of expense claims (S1.42, S1.62b): a claim of a <c>payroll</c> plan gets one payroll
/// input at its approval; a claim of a <c>payment_run</c> plan waits until an <c>expense_payment</c> run reserves it. What a claim still pays is <see cref="BenefitClaimPayment.StillPays"/> and nothing else.
/// The payment's answer marks the claim. The database rule <c>ck_benefit_claims_payment</c> refuses whatever would pay a claim twice. Nothing here reads a patient or a paper.
/// </summary>
internal static class BenefitClaimPayments
{
    /// <summary>
    /// The approved claims of <c>payment_run</c> plans that no run pays yet, in a currency, of the given employees: the amount under the plan's component on the period's last day, or the reason it cannot take it.
    /// </summary>
    public static async Task<List<Payroll.OffCycle.OffCycleRunCreator.WaitingClaim>> WaitingAsync(HrmDbContext db, Guid companyId, string currency, IQueryable<Guid> employmentIds, DateOnly day, CancellationToken ct)
    {
        var rows = await (from c in db.Set<BenefitClaim>().AsNoTracking()
                          join e in db.Set<BenefitEnrollment>().AsNoTracking() on c.EnrollmentId equals e.Id
                          join p in db.Set<BenefitPlan>().AsNoTracking() on e.PlanId equals p.Id
                          where c.CompanyId == companyId && c.Status == BenefitRules.Approved && c.PaidVia == BenefitClaimPayment.PaymentRun && c.PaymentRunId == null && c.PaymentStatus == "pending"
                                && p.CurrencyCode == currency && employmentIds.Contains(e.EmploymentId)
                          orderby c.DecidedAt, c.Id
                          select new { Claim = c, e.EmploymentId, p.ClaimComponentId }).ToListAsync(ct).ConfigureAwait(false);
        var problems = new Dictionary<Guid, string?>();
        foreach (var id in rows.Select(r => r.ClaimComponentId ?? Guid.Empty).Distinct())
        {
            problems[id] = await ExpensePayrollInputs.ComponentProblemAsync(db, companyId, id == Guid.Empty ? null : id, day, ct).ConfigureAwait(false);
        }

        return [.. rows.Select(r => new Payroll.OffCycle.OffCycleRunCreator.WaitingClaim(r.Claim.Id, BenefitRules.ClaimNo(r.Claim.Id), r.EmploymentId,
            r.ClaimComponentId is { } component ? new Dictionary<Guid, decimal> { [component] = StillPays(r.Claim) } : new Dictionary<Guid, decimal>(), problems[r.ClaimComponentId ?? Guid.Empty], Benefit: true))];
    }

    public static decimal StillPays(BenefitClaim claim) => BenefitClaimPayment.StillPays(claim.Status, claim.PaidVia, claim.PaymentStatus, claim.AmountApproved);

    /// <summary>Holds the claims a run is about to pay, before their amounts are read again.</summary>
    public static async Task HoldAsync(HrmDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToArray();
        await db.Set<BenefitClaim>().FromSqlInterpolated($"select * from hrm.benefit_claims where id = any({list}) order by id for update").ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The run pays these claims: it is named on each of them (their reserved inputs are written first).</summary>
    public static async Task ReserveAsync(HrmDbContext db, IReadOnlyCollection<Guid> ids, PayRun run, Guid periodId, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        foreach (var claim in await db.Set<BenefitClaim>().Where(c => ids.Contains(c.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            claim.PaymentRunId = run.Id;
            claim.PayPeriodId = periodId;
            EmploymentApplier.Bump(claim, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The run lets its claims go again, of everybody or of the employees named (<c>PaymentRunSources.ReleaseAsync</c>); the caller cancelled the inputs.</summary>
    public static async Task ReleaseAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid>? employmentIds, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var rows = db.Set<BenefitClaim>().Where(c => c.PaymentRunId == run.Id);
        if (employmentIds is not null)
        {
            rows = rows.Where(c => db.Set<BenefitEnrollment>().Any(e => e.Id == c.EnrollmentId && employmentIds.Contains(e.EmploymentId)));
        }

        foreach (var claim in await rows.ToListAsync(ct).ConfigureAwait(false))
        {
            claim.PaymentRunId = null;
            claim.PayPeriodId = null;
            EmploymentApplier.Bump(claim, now, user);
        }
    }

    /// <summary>
    /// The payment's answer, in its transaction: paid marks the claim paid with the reference; failed keeps it approved until the line is paid again. The same answer twice changes nothing, and a claim that was
    /// paid is never taken back by a later answer.
    /// </summary>
    public static async Task AnswerAsync(HrmDbContext db, Guid claimId, string status, string? reference, Guid? lineId, DateTimeOffset at, Guid user, CancellationToken ct)
    {
        var claim = await db.Set<BenefitClaim>().FirstOrDefaultAsync(c => c.Id == claimId, ct).ConfigureAwait(false);
        if (claim is null || claim.Status != BenefitRules.Approved || !BenefitClaimPayment.ByCompany(claim.PaidVia) || claim.PaymentStatus == status)
        {
            return;
        }

        claim.PaymentStatus = status;
        claim.PaymentReference = reference;
        claim.PaymentLineId = lineId ?? claim.PaymentLineId;
        if (status == "paid")
        {
            claim.Status = BenefitRules.Paid;
            claim.PaidAt = at;
        }

        EmploymentApplier.Bump(claim, at, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The claims of an employment that are not finished (FR-XM-29): waiting for a decision, or approved and not yet paid by the company. A claim the insurer pays does not hold up a settlement.
    /// </summary>
    public static async Task<List<Guid>> OpenAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        await (from c in db.Set<BenefitClaim>().AsNoTracking()
               join e in db.Set<BenefitEnrollment>().AsNoTracking() on c.EnrollmentId equals e.Id
               where e.EmploymentId == employmentId
                     && (c.Status == BenefitRules.Submitted || (c.Status == BenefitRules.Approved && c.PaymentStatus != "paid" && (c.PaidVia == BenefitClaimPayment.Payroll || c.PaidVia == BenefitClaimPayment.PaymentRun)))
               orderby c.CreatedAt, c.Id
               select c.Id).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The ids among <paramref name="ids"/> of claims whose employee's enrolment lies inside the caller's right to make such a run (as <c>PaymentRunQueries.VisibleClaimsAsync</c> for expense claims).</summary>
    public static async Task<List<Guid>> VisibleAsync(HrmDbContext db, IDataScopeFilter scope, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var enrolments = await scope.ApplyActionAsync(db.Set<BenefitEnrollment>().AsNoTracking(), BenefitEnrollmentAccess.Scope, OffCyclePermissions.ExpensePaymentCreate, new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return await db.Set<BenefitClaim>().AsNoTracking().Where(c => ids.Contains(c.Id) && enrolments.Any(e => e.Id == c.EnrollmentId)).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Benefit claims as an open-item source of a leaver (G8, FR-XM-29): one item per claim not decided or not yet paid by the company; its number, never an amount or what it is for.</summary>
internal sealed class BenefitClaimOpenItemSource(HrmDbContext db) : ISeparationOpenItemSource
{
    public const string SourceCode = "benefit_claims";

    public string Code => SourceCode;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken) =>
        [.. (await BenefitClaimPayments.OpenAsync(db, employmentId, cancellationToken).ConfigureAwait(false))
            .Select(id => new SeparationOpenItem(Code, id.ToString(), "hrm.separation.open.benefit_claim", null, BenefitRules.ClaimNo(id), "/payroll/benefits", true))];
}
