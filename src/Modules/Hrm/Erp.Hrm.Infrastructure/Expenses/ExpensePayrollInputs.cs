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

    /// <summary>A pending input of a claim's approved amount for a component, for a period, optionally reserved for one run (<c>for_run_id</c>).</summary>
    public static PayInput New(ExpenseClaim claim, Guid componentId, Guid periodId, decimal amount, Guid? forRunId, DateTimeOffset now, Guid user) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = claim.CompanyId,
        EmploymentId = claim.EmploymentId,
        PayPeriodId = periodId,
        ComponentId = componentId,
        Amount = PayRounding.Internal(amount),
        CurrencyCode = claim.CurrencyCode,
        SourceType = ExpenseEvents.PayInputSource,
        SourceId = claim.Id,
        ForRunId = forRunId,
        Status = "pending",
        CreatedAt = now,
        CreatedBy = user,
        UpdatedAt = now,
        UpdatedBy = user,
        RowVersion = 1,
    };
}
