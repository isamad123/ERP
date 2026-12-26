using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>What was written for one employee, kind and period: the step taken, the net movement and its currency.</summary>
internal sealed record LiabilityWritten(LiabilityStep Step, decimal Movement, string Currency);

/// <summary>
/// The one writer of <c>hrm.liability_accruals</c> (slice S1.44b Build item 6; S1.83b, R-2145, R-2146): brings the balance of an employee's chain of a kind to an amount, in the caller's transaction,
/// by a new row or by a reversal and a new row (append only, FR-XM-05), and raises the event Finance's journal is made from. The monthly accrual uses it with the calculated liability, the final settlement
/// with zero.
/// </summary>
internal static class LiabilityRows
{
    /// <summary>What rows written before S1.83b carry when nothing named a currency; never written any more and never taken over.</summary>
    private const string NoCurrency = "XXX";

    /// <summary>The property of a settlement's leave line that names the leave types with days left and no policy that says what happens to them.</summary>
    public const string UndecidedLeave = "undecidedLeave";

    /// <summary>The <c>basis.status</c> of the rows a final settlement released a balance with.</summary>
    public const string SettledStatus = "settled";

    /// <summary>
    /// Brings the chain to <paramref name="amount"/> in <paramref name="period"/>. The currency is the figure's, else the one the chain already holds, else the pay group's (R-2146): never a placeholder.
    /// <paramref name="preview"/> only says what would be done.
    /// </summary>
    public static async Task<LiabilityWritten> SetAsync(HrmDbContext db, PayPeriod period, Guid employmentId, string kind, decimal amount, string? currency, string payGroupCurrency, object basis, bool preview,
        DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        await LockAsync(db, [employmentId], ct).ConfigureAwait(false);
        var chain = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                           join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                           where a.EmploymentId == employmentId && a.Kind == kind
                           orderby p.EndDate, a.Seq
                           select new { a.Id, a.PayPeriodId, a.Seq, a.Movement, a.ReversesAccrualId, a.CurrencyCode, p.EndDate }).ToListAsync(ct).ConfigureAwait(false);
        var used = currency ?? chain.LastOrDefault(c => c.CurrencyCode.Trim() != NoCurrency)?.CurrencyCode.Trim() ?? payGroupCurrency;
        var chainBalance = chain.Sum(c => c.Movement);
        var reversed = chain.Where(c => c.ReversesAccrualId != null).Select(c => c.ReversesAccrualId!.Value).ToHashSet();
        var live = chain.FirstOrDefault(c => c.PayPeriodId == period.Id && c.ReversesAccrualId == null && !reversed.Contains(c.Id));
        var newest = !chain.Any(c => c.EndDate > period.EndDate);
        var (step, movement) = LiabilityRules.Plan(amount, chainBalance, live?.Movement, newest);
        if (step == LiabilityStep.Skip || preview)
        {
            return new LiabilityWritten(step, movement, used);
        }

        var seq = chain.Where(c => c.PayPeriodId == period.Id).Select(c => c.Seq).DefaultIfEmpty(0).Max();
        var stored = JsonSerializer.SerializeToDocument(basis, JsonSerializerOptions.Web);
        var balance = chainBalance;
        if (step == LiabilityStep.Correct)
        {
            balance -= live!.Movement;
            db.Add(Row(-live.Movement, balance, live.Id));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        db.Add(Row(amount - balance, amount, null));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new LiabilityWritten(step, amount - chainBalance, used);

        LiabilityAccrual Row(decimal rowMovement, decimal rowBalance, Guid? reverses) => new()
        {
            Id = Guid.CreateVersion7(now), CompanyId = period.CompanyId, EmploymentId = employmentId, PayPeriodId = period.Id, Kind = kind, Seq = ++seq, Movement = rowMovement, Balance = rowBalance,
            CurrencyCode = used, Basis = stored, ReversesAccrualId = reverses, CreatedAt = now, CreatedBy = actor,
        };
    }

    /// <summary>Holds the employments until the caller's transaction ends: an accrual and a settlement's release of one person never overtake each other.</summary>
    public static Task LockAsync(HrmDbContext db, Guid[] employmentIds, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = any({employmentIds}) order by id for update", ct);

    /// <summary>
    /// The event of the rows written in this transaction (review S1.44b M1, H2): only the movement written here, so Finance's events add up whatever the order or recalculation. One event per currency:
    /// amounts of two currencies are never added up (R-2146). No employee is named.
    /// </summary>
    public static void Publish(HrmDbContext db, PayPeriod period, IReadOnlyCollection<(string Kind, LiabilityWritten Row)> written, DateTimeOffset now, Guid actor)
    {
        foreach (var currency in written.GroupBy(w => w.Row.Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var batchId = Guid.CreateVersion7(now);
            db.Add(new OutboxMessage
            {
                Id = batchId, OccurredAt = now, EventType = FundEvents.LiabilityAccrued, AggregateType = FundEvents.LiabilityAggregate, AggregateId = period.Id,
                Payload = JsonSerializer.SerializeToDocument(new
                {
                    companyId = period.CompanyId, payPeriodId = period.Id, batchId, periodEnd = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), taxYear = period.TaxYear, periodNo = period.PeriodNo,
                    currencyCode = currency.Key,
                    byKind = currency.GroupBy(w => w.Kind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { kind = g.Key, movement = g.Sum(w => w.Row.Movement) }).ToArray(),
                }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
            });
        }
    }

    /// <summary>The currency of a pay group (the database asks every pay group for one of <c>ref.currencies</c>).</summary>
    public static async Task<string> PayGroupCurrencyAsync(HrmDbContext db, Guid payGroupId, CancellationToken ct) =>
        (await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == payGroupId).Select(g => g.CurrencyCode).SingleAsync(ct).ConfigureAwait(false)).Trim();

    /// <summary>
    /// The employments whose final settlement has settled a kind: its run is locked and it has a complete line of the kind, also one that paid nothing (R-2145). Nothing is owed to them any more, so
    /// nothing is set aside again.
    /// </summary>
    public static IQueryable<Guid> Settled(HrmDbContext db, string kind) =>
        from s in db.Set<FinalSettlement>().AsNoTracking()
        join r in db.Set<PayRun>().AsNoTracking() on s.PayRunId equals (Guid?)r.Id
        join l in db.Set<FinalSettlementLine>().AsNoTracking() on s.Id equals l.SettlementId
        where (s.Status == SettlementStatuses.Approved || s.Status == SettlementStatuses.Paid) && (r.Status == "locked" || r.Status == "paid" || r.Status == "posted" || r.Status == "closed")
              && l.Kind == kind && (l.LineStatus == SettlementLineOutcome.Calculated || l.LineStatus == SettlementLineOutcome.NotApplicable)
        select s.EmploymentId;

    /// <summary>
    /// The closing movement of a leaver (S1.83b, R-2145; the one R-468 left to S1.43), in the transaction of the settlement run's lock: what was set aside for each kind the settlement covers is released to
    /// zero, once, in the settlement's period (or the newest period of the chain when the leaver was still accrued after it). A kind the settlement has no complete line of keeps its balance. Leave days that no
    /// policy decided on keep theirs too: the balance goes down by what the line paid for the other days (review of S1.83b, L7). Answers how many balances were released.
    /// </summary>
    public static async Task<int> ReleaseSettledAsync(HrmDbContext db, PayRun run, FinalSettlement settlement, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(settlement);
        await LockAsync(db, [settlement.EmploymentId], ct).ConfigureAwait(false);
        var complete = await db.Set<FinalSettlementLine>().AsNoTracking()
            .Where(l => l.SettlementId == settlement.Id && (l.LineStatus == SettlementLineOutcome.Calculated || l.LineStatus == SettlementLineOutcome.NotApplicable))
            .Select(l => new { l.Kind, l.Basis, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        // Days still there that no policy decides on are unpaid for want of a rule, not because nothing is owed: what was set aside for them stays (R-2145). The set-aside is one amount for all leave types, so
        // what the line paid for the other days is taken off and the rest is theirs. Nothing is taken off when the line paid nothing, or in another currency than the set-aside.
        var undecided = complete.Where(l => l.Basis.RootElement.TryGetProperty(UndecidedLeave, out _)).Select(l => l.Kind).ToHashSet(StringComparer.Ordinal);
        var released = 0;
        foreach (var kind in LiabilityService.Kinds.Where(k => complete.Any(l => l.Kind == k)))
        {
            var periods = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                                 join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                                 where a.EmploymentId == settlement.EmploymentId && a.Kind == kind
                                 select p).Distinct().ToListAsync(ct).ConfigureAwait(false);
            if (periods.Count == 0)
            {
                continue; // nothing was ever set aside
            }

            var own = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
            var period = periods.Append(own).OrderByDescending(p => p.EndDate).ThenByDescending(p => p.Id == own.Id).First();
            var groupCurrency = await PayGroupCurrencyAsync(db, period.PayGroupId, ct).ConfigureAwait(false);
            var stays = 0m;
            if (undecided.Contains(kind))
            {
                var rows = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                                  join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                                  where a.EmploymentId == settlement.EmploymentId && a.Kind == kind
                                  orderby p.EndDate, a.Seq
                                  select new { a.Movement, a.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
                var currency = rows.Select(a => a.CurrencyCode.Trim()).LastOrDefault(c => c != NoCurrency) ?? groupCurrency;
                var paid = complete.Where(l => l.Kind == kind && Currency(l.Basis) == currency).Sum(l => l.Amount);
                if (paid <= 0m)
                {
                    continue;
                }

                stays = Math.Max(0m, rows.Sum(a => a.Movement) - paid);
            }

            var basis = new { status = SettledStatus, amount = stays, asOf = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), detail = "final settlement " + run.RunNo };
            var written = await SetAsync(db, period, settlement.EmploymentId, kind, stays, null, groupCurrency, basis, preview: false, now, actor, ct).ConfigureAwait(false);
            if (written.Step == LiabilityStep.Skip || written.Movement == 0m)
            {
                continue;
            }

            Publish(db, period, [(kind, written)], now, actor);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            released++;
        }

        return released;

        static string? Currency(JsonDocument basis) => basis.RootElement.TryGetProperty("currencyCode", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()!.Trim() : null;
    }
}
