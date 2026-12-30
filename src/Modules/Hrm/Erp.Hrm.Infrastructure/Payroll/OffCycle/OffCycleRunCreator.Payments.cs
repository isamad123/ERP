using System.Text.Json;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// The off-cycle runs that pay what was decided elsewhere (slice S1.62b Build items 8 to 10; R-179, R-385, CR-124): an <c>expense_payment</c> run pays approved claims routed
/// <c>payment_batch</c>, a <c>held_release</c> run pays held salaries released for a separate run. The claims or holds are fixed when the run is made and reserved for it in the
/// same transaction (claim <c>payment_run_id</c> with an input per reimbursement component reserved by <c>for_run_id</c>; hold <c>release_run_id</c>), so nothing is paid twice;
/// the database rules refuse a claim or hold another run took meanwhile. The run then goes through the same stages, lock, payment batches and journal as every run.
/// </summary>
internal sealed partial class OffCycleRunCreator
{
    public const string ClaimNotWaiting = P + "claim_not_waiting";
    public const string ClaimComponent = P + "claim_component";
    public const string HoldNotWaiting = P + "hold_not_waiting";
    public const string ReleaseComponent = P + "release_component";
    public const string SeparateRunOff = P + "separate_run_off";
    public const string SourceChanged = P + "source_changed";

    public const string OwnPay = P + "own_pay";

    private static readonly string[] FinalRun = ["locked", "paid", "posted", "closed"];

    /// <summary>Whether one of the employments is the given user's own, by the person (FR-XM-32, R-3348: nobody pays their own claim or released salary).</summary>
    private async Task<bool> OwnPayAsync(Guid? ownPayOf, List<Guid> members, CancellationToken ct) =>
        ownPayOf is { } user && await OwnRows.OfPerson(db, user).AnyAsync(e => members.Contains(e.Id), ct).ConfigureAwait(false);

    /// <summary>An approved claim waiting for an expense payment run: its employee, the approved amount per reimbursement component, and the components that cannot take it.</summary>
    internal sealed record WaitingClaim(Guid ClaimId, string ClaimNo, Guid EmploymentId, IReadOnlyDictionary<Guid, decimal> ByComponent, string? Problem, bool Benefit = false)
    {
        /// <summary>The source type of the inputs that pay it (G8: an expense claim or a claim under a benefit plan).</summary>
        public string SourceType => Benefit ? Erp.Hrm.Contracts.Compensation.BenefitClaimEvents.PayInputSource : ExpenseEvents.PayInputSource;
    }

    /// <summary>A released hold waiting for a held-salary release run: the held result and its net.</summary>
    internal sealed record WaitingHold(Guid HoldId, Guid EmploymentId, Guid HeldRunId, string HeldRunNo, Guid ResultId, decimal Net, DateOnly PeriodStart);

    private async Task<OffCycleRunOutcome> PaymentRunAsync(OffCycleRunCreate request, PayGroup payGroup, PayPeriod period, Guid? ownPayOf, CancellationToken ct)
    {
        var asked = (request.SourceIds ?? []).Distinct().ToList();
        if (request.Kind == PayRunKinds.ExpensePayment)
        {
            var waiting = await WaitingClaimsAsync(db, payGroup, period, ct).ConfigureAwait(false);
            var chosen = asked.Count == 0 ? waiting : waiting.Where(c => asked.Contains(c.ClaimId)).ToList();
            var missing = asked.Where(id => waiting.All(c => c.ClaimId != id)).Take(50).ToList();
            if (missing.Count > 0)
            {
                return Refused(ClaimNotWaiting, new() { ["claimIds"] = missing });
            }

            var unusable = chosen.Where(c => c.Problem is not null).Take(50).Select(c => new { claimId = c.ClaimId, claimNo = c.ClaimNo, code = c.Problem }).ToList();
            if (unusable.Count > 0)
            {
                return Refused(ClaimComponent, new() { ["claims"] = unusable });
            }

            var members = chosen.Select(c => c.EmploymentId).Distinct().Order().ToList();
            if (members.Count == 0)
            {
                return Refused(NoMembers, new() { ["kind"] = request.Kind });
            }

            if (await OwnPayAsync(ownPayOf, members, ct).ConfigureAwait(false))
            {
                return Refused(OwnPay);
            }

            var facts = new Dictionary<string, object?> { ["kind"] = request.Kind, ["members"] = members.Count, ["chosenBy"] = asked.Count > 0 ? "list" : "rule", ["claims"] = chosen.Count };
            return await MakeAsync(payGroup, period, request.Kind, members, facts, async run =>
            {
                var now = clock.UtcNow;
                var ids = chosen.Select(c => c.ClaimId).ToArray();

                // Review S1.75d H1: the claims are held first and the amounts worked out again from the held rows. A card statement being imported, or a decision, that had one of them
                // is finished by now, and what it left is what is paid. A claim that no longer waits stops the run: somebody looks at the list again.
                var claims = await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = any({ids}) order by id for update").ToListAsync(ct).ConfigureAwait(false);
                await Compensation.BenefitClaimPayments.HoldAsync(db, ids, ct).ConfigureAwait(false); // G8: held for the same reason
                var held = (await WaitingClaimsAsync(db, payGroup, period, ct).ConfigureAwait(false)).Where(c => ids.Contains(c.ClaimId) && c.Problem is null).ToList();
                if (held.Count < ids.Length)
                {
                    return Refused(SourceChanged, new() { ["claimIds"] = ids.Except(held.Select(c => c.ClaimId)).Take(50).ToList() });
                }

                foreach (var c in held)
                {
                    foreach (var (componentId, amount) in c.ByComponent.OrderBy(kv => kv.Key))
                    {
                        db.Add(ExpensePayrollInputs.New(run.CompanyId, c.EmploymentId, payGroup.CurrencyCode, c.SourceType, c.ClaimId, componentId, period.Id, amount, run.Id, now, actor.UserId));
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false); // the inputs first: the claim names the run they are reserved for
                foreach (var claim in claims)
                {
                    claim.PaymentRunId = run.Id;
                    claim.PayPeriodId = period.Id;
                    EmploymentApplier.Bump(claim, now, actor.UserId);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await Compensation.BenefitClaimPayments.ReserveAsync(db, [.. held.Where(c => c.Benefit).Select(c => c.ClaimId)], run, period.Id, now, actor.UserId, ct).ConfigureAwait(false);
                return null;
            }, ct).ConfigureAwait(false);
        }

        // held_release: only where the company offers "pay now" (setting hrm.pay.hold_release_mode), with a pass-through component.
        if (request.ReleaseComponentId is not { } componentId || !await PlainComponentAsync(payGroup.CompanyId, componentId, period.EndDate, ct, "earning", "reimbursement").ConfigureAwait(false))
        {
            return Refused(ReleaseComponent);
        }

        var holds = await WaitingHoldsAsync(db, payGroup.Id, period.StartDate, ct).ConfigureAwait(false);
        var picked = asked.Count == 0 ? holds : holds.Where(h => asked.Contains(h.HoldId)).ToList();
        var absent = asked.Where(id => holds.All(h => h.HoldId != id)).Take(50).ToList();
        if (absent.Count > 0)
        {
            return Refused(HoldNotWaiting, new() { ["holdIds"] = absent });
        }

        var people = picked.Select(h => h.EmploymentId).Distinct().Order().ToList();
        if (people.Count == 0)
        {
            return Refused(NoMembers, new() { ["kind"] = request.Kind });
        }

        if (await OwnPayAsync(ownPayOf, people, ct).ConfigureAwait(false))
        {
            return Refused(OwnPay);
        }

        var stage = new Dictionary<string, object?>
        {
            ["kind"] = request.Kind, ["members"] = people.Count, ["chosenBy"] = asked.Count > 0 ? "list" : "rule", ["holds"] = picked.Count, ["releaseComponentId"] = componentId,
        };
        return await MakeAsync(payGroup, period, request.Kind, people, stage, async run =>
        {
            var now = clock.UtcNow;
            var ids = picked.Select(h => h.HoldId).ToList();
            foreach (var hold in await db.Set<SalaryHold>().Where(h => ids.Contains(h.Id)).ToListAsync(ct).ConfigureAwait(false))
            {
                hold.ReleaseRunId = run.Id;
                EmploymentApplier.Bump(hold, now, actor.UserId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The approved claims routed <c>payment_batch</c> that no run pays yet (payment status pending, no payment run), in the pay group's currency, of employees assigned to the pay
    /// group on some day of the period: the approved amount of each line under its category's reimbursement component on the period's last day, or the reason it has none. G8 (R-3314): and
    /// the approved claims of benefit plans paid by a run, after them.
    /// </summary>
    internal static async Task<List<WaitingClaim>> WaitingClaimsAsync(HrmDbContext db, PayGroup payGroup, PayPeriod period, CancellationToken ct)
    {
        var currency = payGroup.CurrencyCode.Trim();
        var inGroup = from a in db.Set<EmploymentAssignment>().AsNoTracking()
                      join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                      where a.PayGroupId == payGroup.Id && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo > period.StartDate)
                            && e.CompanyId == payGroup.CompanyId && e.Status != "cancelled" && e.JoiningDate <= period.EndDate
                            && (e.SeparationDate == null || e.SeparationDate >= period.StartDate)
                      select e.Id;
        var claims = await db.Set<ExpenseClaim>().AsNoTracking()
            .Where(c => c.CompanyId == payGroup.CompanyId && c.Status == "approved" && c.ReimburseVia == ExpenseReimbursement.PaymentBatch && c.PaymentRunId == null
                        && (c.PaymentStatus == "pending" || c.PaymentStatus == "none") && c.CurrencyCode == currency && inGroup.Contains(c.EmploymentId))
            .OrderBy(c => c.ClaimNo).ToListAsync(ct).ConfigureAwait(false);
        var claimIds = claims.Select(c => c.Id).ToList();
        var lines = await (from l in db.Set<ExpenseClaimLine>().AsNoTracking()
                           join k in db.Set<ExpenseCategory>().AsNoTracking() on l.CategoryId equals k.Id
                           where claimIds.Contains(l.ClaimId) && l.ApprovedAmount > 0m && !l.CompanyPaid // S1.75d (R-2051): the company paid these to the card issuer
                           select new { l.ClaimId, Amount = l.ApprovedAmount!.Value, k.ReimbursementComponentId, l.CompanyPaid }).ToListAsync(ct).ConfigureAwait(false);
        var problems = new Dictionary<Guid, string?>();
        foreach (var id in lines.Select(l => l.ReimbursementComponentId).Distinct())
        {
            problems[id ?? Guid.Empty] = await ExpensePayrollInputs.ComponentProblemAsync(db, payGroup.CompanyId, id, period.EndDate, ct).ConfigureAwait(false);
        }

        var benefits = await Compensation.BenefitClaimPayments.WaitingAsync(db, payGroup.CompanyId, currency, inGroup, period.EndDate, ct).ConfigureAwait(false);
        return [.. claims.Select(c =>
        {
            var mine = lines.Where(l => l.ClaimId == c.Id).ToList();
            var problem = mine.Select(l => problems[l.ReimbursementComponentId ?? Guid.Empty]).FirstOrDefault(p => p is not null);
            var byComponent = ClaimPayableRules.ByComponent(mine.Select(l => new PayableLine(l.ReimbursementComponentId, l.Amount, l.CompanyPaid)), c.AdvanceAppliedTotal); // R-2058
            return new WaitingClaim(c.Id, c.ClaimNo, c.EmploymentId, byComponent, mine.Count == 0 ? ExpenseClaimService.NoComponent : problem);
        }), .. benefits];
    }

    /// <summary>
    /// The holds of the pay group released for a separate run and paid by none yet: the held run is locked or later, its result has a net, is not reversed and has no payment line
    /// that counts (the database refuses such a reservation too). Review S1.62 finding 5: only holds of a period that starts on or before <paramref name="paidInPeriodStart"/>,
    /// the start of the release run's period (as the next regular run pays them, <c>ReleasedToPayAsync</c>); null: every period (the waiting list without a period).
    /// </summary>
    internal static async Task<List<WaitingHold>> WaitingHoldsAsync(HrmDbContext db, Guid payGroupId, DateOnly? paidInPeriodStart, CancellationToken ct) =>
        await (from h in db.Set<SalaryHold>().AsNoTracking()
               join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
               join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
               join x in db.Set<PayResult>().AsNoTracking() on new { RunId = r.Id, h.EmploymentId } equals new { RunId = x.PayRunId, x.EmploymentId }
               where h.Status == "released" && h.ReleaseMode == HoldReleaseModes.SeparateRun && h.ReleaseRunId == null && r.PayGroupId == payGroupId && FinalRun.Contains(r.Status)
                     && (paidInPeriodStart == null || p.StartDate <= paidInPeriodStart)
                     && x.Net > 0m
                     && !db.Set<PayResultReversal>().Any(v => v.ResultId == x.Id)
                     && !db.Set<PaymentLine>().Any(l => l.ResultId == x.Id && l.Status != "failed" && l.Status != "reissued" && l.BatchStatus != "cancelled")
               orderby p.StartDate, h.EmploymentId
               select new WaitingHold(h.Id, h.EmploymentId, r.Id, r.RunNo, x.Id, x.Net, p.StartDate)).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Whether a component may carry an amount that belongs to no base: the company's, active, of one of the kinds, with a version in force at the period's end that is not
    /// statutory and sets no flag at all, so the line counts in no tax, contribution or other base (a held net, whose run already counted the salary, R-736; S1.82a: an early
    /// payment and its "already paid" line, R-2101).
    /// </summary>
    internal async Task<bool> PlainComponentAsync(Guid companyId, Guid componentId, DateOnly end, CancellationToken ct, params string[] kinds)
    {
        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == componentId && c.CompanyId == companyId && !c.IsDeleted && c.IsActive, ct).ConfigureAwait(false);
        if (component is null || !kinds.Contains(component.Kind, StringComparer.Ordinal))
        {
            return false;
        }

        var flags = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => v.ComponentId == componentId && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > end))
            .Select(v => v.StatutoryFlags).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return flags is not null && (flags.RootElement.ValueKind != JsonValueKind.Object || !flags.RootElement.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.True));
    }
}

/// <summary>How a release after the held run's lock is paid (<c>hrm.salary_holds.release_mode</c>, setting <c>hrm.pay.hold_release_mode</c>; S1.62b).</summary>
internal static class HoldReleaseModes
{
    public const string NextRegular = "next_regular";
    public const string SeparateRun = "separate_run";
    public const string SettingKey = Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmPayHoldReleaseMode;
}
