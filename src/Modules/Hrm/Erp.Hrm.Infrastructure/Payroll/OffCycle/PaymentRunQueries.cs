using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// What an <c>expense_payment</c> or <c>held_release</c> run of a pay group would pay (slice S1.62b Build item 13): the approved claims routed <c>payment_batch</c> that no run pays
/// yet, and the holds released for a separate run that no run pays yet. Rows in the caller's data scope; amounts only with the salary class (the claim's approved total, the held
/// result's net), recorded in the access log before they leave (FR-KRN-AUD-02). Exactly the lists the run creator takes when it is given no list.
/// </summary>
internal sealed class PaymentRunQueries(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog) : IPaymentRunQueries
{
    private static PeopleResult Empty => new(PeopleOutcome.Done, Body: new { items = Array.Empty<object>(), hidden = 0 });

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> WaitingClaimsAsync(Guid payGroupId, Guid payPeriodId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(OffCyclePermissions.ExpensePaymentCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (group, period) = await GroupAsync(payGroupId, payPeriodId, OffCyclePermissions.ExpensePaymentCreate, cancellationToken).ConfigureAwait(false);
        if (group is null || period is null)
        {
            return Empty; // a list: a pay group or period the caller cannot see has nothing waiting
        }

        var waiting = await OffCycleRunCreator.WaitingClaimsAsync(db, group, period, cancellationToken).ConfigureAwait(false);
        var ids = waiting.Select(w => w.ClaimId).ToList();
        var visible = await scope.ApplyActionAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(c => ids.Contains(c.Id)), ExpenseClaimAccess.Scope, OffCyclePermissions.ExpensePaymentCreate, Source, cancellationToken).ConfigureAwait(false);
        var claims = await visible.ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(ExpenseClaimAccess.Fields, ExpenseClaimAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(claims, Source, cancellationToken).ConfigureAwait(false);
        var employeeIds = claims.Select(c => c.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => employeeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var items = new List<Dictionary<string, object?>>();
        var shown = 0;
        foreach (var (claim, i) in claims.Select((c, i) => (c, i)).OrderBy(x => x.c.ClaimNo, StringComparer.Ordinal))
        {
            var w = waiting.First(x => x.ClaimId == claim.Id);
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["claimId"] = claim.Id, ["claimNo"] = claim.ClaimNo, ["employmentId"] = claim.EmploymentId, ["employeeNo"] = numbers.GetValueOrDefault(claim.EmploymentId),
                ["title"] = claim.Title, ["currencyCode"] = claim.CurrencyCode, ["submittedAt"] = claim.SubmittedAt, ["problem"] = w.Problem,
            };
            if (access[i].Of("approved_total") >= FieldAccessLevel.ReadOnly)
            {
                item["approvedTotal"] = claim.ApprovedTotal;
                item["payable"] = Erp.Hrm.Application.Expenses.ClaimPayableRules.Payable(claim.ApprovedTotal ?? 0m, claim.CompanyPaidTotal, claim.AdvanceAppliedTotal); // S1.75d (R-2058): what a run pays
                shown++;
            }

            items.Add(item);
        }

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.expense_claims", null, ["approved_total"], "view", shown, cancellationToken).ConfigureAwait(false);
        }

        var benefits = await BenefitItemsAsync([.. waiting.Where(w => w.Benefit)], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = items.Concat(benefits).ToList(), hidden = waiting.Count - claims.Count - benefits.Count });
    }

    /// <summary>
    /// G8 (R-3314): the benefit claims among those waiting, in the caller's right to make such a run. That somebody has one, its number and the amount are what a payment needs; the plan's name only for whoever may read
    /// claims, never a patient, a reason or a paper. The amount follows the salary class and is logged.
    /// </summary>
    private async Task<List<Dictionary<string, object?>>> BenefitItemsAsync(List<OffCycleRunCreator.WaitingClaim> waiting, CancellationToken ct)
    {
        if (waiting.Count == 0)
        {
            return [];
        }

        var visible = await Compensation.BenefitClaimPayments.VisibleAsync(db, scope, [.. waiting.Select(w => w.ClaimId)], ct).ConfigureAwait(false);
        var rows = await (from c in db.Set<BenefitClaim>().AsNoTracking()
                          join e in db.Set<BenefitEnrollment>().AsNoTracking() on c.EnrollmentId equals e.Id
                          join p in db.Set<BenefitPlan>().AsNoTracking() on e.PlanId equals p.Id
                          join m in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals m.Id
                          where visible.Contains(c.Id)
                          select new { Claim = c, Enrolment = e, p.Code, p.CurrencyCode, m.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false);
        var readable = (await (await scope.ApplyActionAsync(db.Set<BenefitEnrollment>().AsNoTracking(), BenefitEnrollmentAccess.Scope, Erp.Hrm.Contracts.Compensation.CompensationPermissions.ClaimsRead, Source, ct).ConfigureAwait(false))
            .Where(e => rows.Select(r => r.Enrolment.Id).Contains(e.Id)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var access = await Compensation.BenefitService.ClaimAccessAsync(fields, [.. rows.Select(r => r.Enrolment)], Source, ct).ConfigureAwait(false);
        var items = new List<Dictionary<string, object?>>();
        var shown = 0;
        foreach (var w in waiting)
        {
            if (rows.FindIndex(r => r.Claim.Id == w.ClaimId) is var i && i < 0)
            {
                continue;
            }

            var r = rows[i];
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["claimId"] = r.Claim.Id, ["claimNo"] = w.ClaimNo, ["employmentId"] = r.Enrolment.EmploymentId, ["employeeNo"] = r.EmployeeNo, ["kind"] = "benefit",
                ["title"] = readable.Contains(r.Enrolment.Id) ? r.Code : null, ["currencyCode"] = r.CurrencyCode, ["submittedAt"] = r.Claim.CreatedAt, ["problem"] = w.Problem,
            };
            if (access[r.Enrolment.Id].Shows("amount_approved"))
            {
                item["approvedTotal"] = r.Claim.AmountApproved;
                item["payable"] = Compensation.BenefitClaimPayments.StillPays(r.Claim);
                shown++;
            }

            items.Add(item);
        }

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.benefit_claims", rows[0].Claim.CompanyId, ["amount_approved"], "view", shown, ct).ConfigureAwait(false);
        }

        return items;
    }

    public async Task<PeopleResult> WaitingHoldsAsync(Guid payGroupId, Guid? payPeriodId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(OffCyclePermissions.HoldManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (group, period) = await GroupAsync(payGroupId, payPeriodId, OffCyclePermissions.HoldManage, cancellationToken).ConfigureAwait(false);
        if (group is null || (payPeriodId is not null && period is null))
        {
            return Empty;
        }

        var waiting = await OffCycleRunCreator.WaitingHoldsAsync(db, group.Id, period?.StartDate, cancellationToken).ConfigureAwait(false);
        var holdIds = waiting.Select(w => w.HoldId).ToList();
        var visibleIds = (await (await scope.ApplyActionAsync(db.Set<SalaryHold>().AsNoTracking().Where(h => holdIds.Contains(h.Id)), SalaryHoldAccess.Scope, OffCyclePermissions.HoldManage, Source, cancellationToken).ConfigureAwait(false))
            .Select(h => h.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var rows = waiting.Where(w => visibleIds.Contains(w.HoldId)).ToList();
        var resultIds = rows.Select(r => r.ResultId).ToList();
        var results = await db.Set<PayResult>().AsNoTracking().Where(x => resultIds.Contains(x.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(results, Source, cancellationToken).ConfigureAwait(false);
        var employeeIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => employeeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var shown = 0;
        var items = rows.Select(r =>
        {
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["holdId"] = r.HoldId, ["employmentId"] = r.EmploymentId, ["employeeNo"] = numbers.GetValueOrDefault(r.EmploymentId), ["heldRunId"] = r.HeldRunId,
                ["heldRunNo"] = r.HeldRunNo, ["resultId"] = r.ResultId, ["periodStart"] = r.PeriodStart,
            };
            var index = results.FindIndex(x => x.Id == r.ResultId);
            if (index >= 0 && access[index].Of("net") >= FieldAccessLevel.ReadOnly)
            {
                item["net"] = r.Net;
                shown++;
            }

            return item;
        }).ToList();
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.pay_results", null, ["net"], "view", shown, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items, hidden = waiting.Count - rows.Count });
    }

    /// <summary>The ids among <paramref name="ids"/> of claims the caller may read and pay (review S1.62 finding 4: a run pays only what its maker may see; S1.84c, R-2600).</summary>
    internal static async Task<HashSet<Guid>> VisibleClaimsAsync(HrmDbContext db, IDataScopeFilter scope, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        var q = await scope.ApplyActionAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(c => list.Contains(c.Id)), ExpenseClaimAccess.Scope, OffCyclePermissions.ExpensePaymentCreate, new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return [.. await q.Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false), .. await Compensation.BenefitClaimPayments.VisibleAsync(db, scope, ids, ct).ConfigureAwait(false)]; // G8: benefit claims too
    }

    /// <summary>The ids among <paramref name="ids"/> of holds the caller may read and release (review S1.62 finding 4; S1.84c, R-2600).</summary>
    internal static async Task<HashSet<Guid>> VisibleHoldsAsync(HrmDbContext db, IDataScopeFilter scope, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        var q = await scope.ApplyActionAsync(db.Set<SalaryHold>().AsNoTracking().Where(h => list.Contains(h.Id)), SalaryHoldAccess.Scope, OffCyclePermissions.HoldManage, new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return [.. await q.Select(h => h.Id).ToListAsync(ct).ConfigureAwait(false)];
    }

    /// <summary>The pay group (and period of it) when the caller may read its runs and holds the right in its company.</summary>
    private async Task<(PayGroup? Group, PayPeriod? Period)> GroupAsync(Guid payGroupId, Guid? payPeriodId, string permission, CancellationToken ct)
    {
        var group = await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == payGroupId && !g.IsDeleted, ct).ConfigureAwait(false);
        if (group is null)
        {
            return (null, null);
        }

        var probe = new PayRun { CompanyId = group.CompanyId, RunNo = string.Empty, Kind = PayRunKinds.Regular, CurrencyCode = group.CurrencyCode, Status = "created", StageLog = System.Text.Json.JsonDocument.Parse("[]") };
        if (!await scope.AllowsActionAsync(probe, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false))
        {
            return (null, null);
        }

        if (payPeriodId is not { } pid)
        {
            return (group, null);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == pid && p.PayGroupId == group.Id, ct).ConfigureAwait(false);
        return (group, period);
    }
}
