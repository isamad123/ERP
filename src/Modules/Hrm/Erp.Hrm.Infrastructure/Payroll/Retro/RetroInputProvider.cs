using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>
/// Pending retroactive adjustments into the next open regular run (slice S1.39a Build item 2, FR-HRM-PAY-16, FR-XM-26; ruling Q2): every pending adjustment of an
/// employee whose original period ended before the run's period starts becomes an arrears item of its component, dated by the first day of its original period
/// (<see cref="PayInputItem.PeriodStart"/>), so the engine pays one line per component and period (<c>pay_result_lines.period_start</c>) and the tax calculator treats it
/// as arrears (S1.36b). Reading changes nothing: the adjustment is marked applied when the run locks (<see cref="RetroLocking"/>), so a recalculation, an exclusion or a
/// cancelled run never has to give it back.
/// <para>S1.39b: correction and final-settlement runs take them too (Q2 urgent arrears, Q7 a leaver's); bonus and advance runs never. An adjustment the run cannot pay
/// waits for a later run instead of stopping the employee (CR-112 S1.39a detail m, review S1.39a finding 4): its component has no version in force at the end of the
/// run's period or that version is statutory, or it was deferred from this run (a held decision, <see cref="RetroAdjustmentService"/>, kept in the run's stage log as
/// <c>retro_deferred</c>). Validation shows the employee with the warning <c>retro_waiting</c>.</para>
/// </summary>
internal sealed class RetroInputProvider(HrmDbContext db) : IPayInputProvider
{
    public string Code => RetroCodes.Provider;

    public bool Serves(string runKind, bool full) => runKind is PayRunKinds.Regular or PayRunKinds.Correction or PayRunKinds.FinalSettlement;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == request.PayRunId).Select(r => new { r.Kind, r.CurrencyCode, r.StageLog }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (run is null || !Serves(request.RunKind, request.Full)) // S1.82a: the kind asked for (an early salary projection asks as the regular run)
        {
            return [];
        }

        var rows = await PayableAsync(db, request.CompanyId, run.CurrencyCode, request.PeriodStart, request.PeriodEnd, request.EmploymentIds.ToList(), Deferred(run.StageLog), cancellationToken).ConfigureAwait(false);
        var converted = await ConvertedAsync(db, run.CurrencyCode, rows, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new PayInputItem(r.EmploymentId, RetroCodes.Provider, RetroCodes.Source, r.Id, ComponentId: r.ComponentId, Amount: r.Amount, PeriodStart: r.PeriodStart,
            Converted: converted.Contains(r.Id) ? true : null))];
    }

    /// <summary>
    /// The adjustments that hold money converted from another currency (S1.75b review L4, R-2185): the result of their month was worked out with an exchange rate, or the salary of the month is
    /// agreed in another currency now. Only a month with an approved rate is looked at, so a customer that pays in one currency reads nothing more than that there is none.
    /// </summary>
    private static async Task<HashSet<Guid>> ConvertedAsync(HrmDbContext db, string currency, List<Pending> rows, CancellationToken ct)
    {
        var found = new HashSet<Guid>();
        var periods = rows.Select(r => r.PeriodId).Distinct().ToList();
        var rated = periods.Count == 0 ? [] : await db.Set<PayPeriodRate>().AsNoTracking().Where(r => periods.Contains(r.PayPeriodId)).Select(r => r.PayPeriodId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        foreach (var month in rows.Where(r => rated.Contains(r.PeriodId)).GroupBy(r => (r.EmploymentId, r.PeriodId, r.RunId)))
        {
            var (employment, period, runId) = month.Key;
            var agreed = await (from p in db.Set<PayPeriod>().AsNoTracking()
                                join c in CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()) on employment equals c.EmploymentId
                                where p.Id == period && c.ValidFrom <= p.EndDate && (c.ValidTo == null || c.ValidTo > p.StartDate) && c.CurrencyCode != currency
                                select c.Id).AnyAsync(ct).ConfigureAwait(false);
            var stored = agreed ? null : await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && e.EmploymentId == employment).Select(e => e.Snapshot).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (agreed || (stored?.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && Erp.Hrm.Application.Payroll.PaySnapshotCodec.Read(Erp.Hrm.Application.Payroll.PaySnapshotCodec.Unpack(stored)).Rates is { Count: > 0 }))
            {
                found.UnionWith(month.Select(r => r.Id));
            }
        }

        return found;
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A pending adjustment as a run reads it.</summary>
    internal sealed record Pending(Guid Id, Guid EmploymentId, Guid ComponentId, decimal Amount, DateOnly PeriodStart, Guid PeriodId, Guid RunId);

    /// <summary>
    /// The pending adjustments of the employees that a run of the period can pay: original period ended before the run's starts, in the run's currency (review S1.39a
    /// finding 8), not deferred from the run, and of a component with a version in force at the period's end that is not statutory.
    /// </summary>
    internal static async Task<List<Pending>> PayableAsync(HrmDbContext db, Guid companyId, string currency, DateOnly periodStart, DateOnly periodEnd, List<Guid> ids, IReadOnlySet<Guid> deferred, CancellationToken ct)
    {
        var all = await WaitingAsync(db, companyId, currency, periodStart, ids, ct).ConfigureAwait(false);
        var componentIds = all.Select(a => a.ComponentId).Distinct().ToList();
        var payable = (await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= periodEnd && (v.ValidTo == null || v.ValidTo > periodEnd))
            .Select(v => new { v.ComponentId, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false))
            .Where(v => !(v.StatutoryFlags.RootElement.TryGetProperty("statutory", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.True))
            .Select(v => v.ComponentId).ToHashSet();
        return [.. all.Where(a => !deferred.Contains(a.Id) && payable.Contains(a.ComponentId))];
    }

    /// <summary>Every pending adjustment of the employees whose original period ended before <paramref name="periodStart"/>, in the currency (payable or not).</summary>
    internal static async Task<List<Pending>> WaitingAsync(HrmDbContext db, Guid companyId, string currency, DateOnly periodStart, List<Guid> ids, CancellationToken ct) =>
        await (from a in db.Set<RetroAdjustment>().AsNoTracking()
               join p in db.Set<PayPeriod>().AsNoTracking() on a.OriginalPayPeriodId equals p.Id
               // An adjustment in another currency than the run's waits (review S1.39a finding 8): an amount is never paid as another currency.
               where ids.Contains(a.EmploymentId) && a.CompanyId == companyId && a.Status == "pending" && p.EndDate < periodStart && a.CurrencyCode == currency
               orderby a.EmploymentId, p.StartDate, a.ComponentId, a.Id
               select new Pending(a.Id, a.EmploymentId, a.ComponentId, a.Amount, p.StartDate, p.Id, a.OriginalRunId)).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The adjustments deferred from a run: every <c>retro_deferred</c> entry of its stage log (S1.39b).</summary>
    internal static HashSet<Guid> Deferred(System.Text.Json.JsonDocument stageLog) =>
        [.. Engine.PayCalculator.Entries(stageLog).Where(e => e["stage"]?.GetValue<string>() == RetroAdjustmentService.DeferredStage)
            .SelectMany(e => (e["adjustmentIds"] as System.Text.Json.Nodes.JsonArray ?? []).Select(n => Guid.TryParse(n?.GetValue<string>(), out var g) ? g : Guid.Empty))
            .Where(g => g != Guid.Empty)];
}
