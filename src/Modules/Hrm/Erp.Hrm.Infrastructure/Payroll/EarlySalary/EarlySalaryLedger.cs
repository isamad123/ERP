using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.EarlySalary;

/// <summary>The statuses of an early salary release (<c>hrm.early_salary_releases.status</c>) and the kinds of its ledger entries.</summary>
internal static class EarlySalaryCodes
{
    public const string Reserved = "reserved";
    public const string Released = "released";
    public const string Reversed = "reversed";
    public const string Cancelled = "cancelled";

    public const string Paid = "paid";
    public const string Recovered = "recovered";
    public const string Returned = "returned";
    public const string ReversedEntry = "reversed";
    public const string SettlementRecovery = "settlement_recovery";
    public const string WriteOff = "write_off";

    /// <summary>The source of the input items and the open item source of a leaver's clearance.</summary>
    public const string Source = "hrm.early_salary_releases";
    public const string OpenItemSource = "early_salary";

    /// <summary>The settlement line that recovers an unbalanced release.</summary>
    public const string SettlementLine = "early_salary_recovery";
}

/// <summary>A release with something still to be taken off: the balance, the deduction component it is taken with, and its period.</summary>
internal sealed record EarlyBalance(Guid ReleaseId, Guid EmploymentId, Guid ComponentId, Guid PayPeriodId, DateOnly PeriodStart, decimal Balance);

/// <summary>
/// The ledger of early payments (slice S1.82a Build items 5 to 7 and 11; CR-201, R-2096 to R-2106; FR-XM-05, FR-XM-27, FR-XM-29). The balance of a release is the sum of its entries. Every write is
/// made in the caller's transaction, after the run it belongs to moved (the early run's lock, a period-paying run's lock, its reopen, a result's reversal, a settlement's lock, a write-off); the
/// database checks each entry again and never lets a balance go below zero.
/// </summary>
internal static class EarlySalaryLedger
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>
    /// The two locks that decide a person's month (the early run's and the regular or final-settlement run's) hold the pay period, so they never pass each other (R-2104). Taken after the run row,
    /// as the close of the regular run takes them.
    /// </summary>
    public static Task HoldPeriodAsync(HrmDbContext db, Guid payPeriodId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_periods where id = {payPeriodId} for no key update", ct);

    /// <summary>
    /// What a run of the period may take off for the employees: the release of the period itself and the balances carried from periods that start earlier, in the run's currency, oldest first.
    /// </summary>
    public static async Task<List<EarlyBalance>> DueAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, Guid payPeriodId, DateOnly periodStart, string currency, CancellationToken ct)
    {
        var ids = employmentIds.ToList();
        return await (from r in db.Set<EarlySalaryRelease>().AsNoTracking()
                      join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                      where ids.Contains(r.EmploymentId) && r.Status == EarlySalaryCodes.Released && r.CurrencyCode == currency && (r.PayPeriodId == payPeriodId || p.StartDate < periodStart)
                      let balance = db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == r.Id).Sum(t => t.Amount)
                      where balance > 0m
                      orderby r.EmploymentId, p.StartDate, r.Id
                      select new EarlyBalance(r.Id, r.EmploymentId, r.RecoveryComponentId, r.PayPeriodId, p.StartDate, balance)).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every balance of one employment, whatever its period (a leaver's clearance and settlement).</summary>
    public static async Task<List<(EarlySalaryRelease Release, decimal Balance)>> OpenAsync(HrmDbContext db, Guid employmentId, CancellationToken ct)
    {
        var rows = await db.Set<EarlySalaryRelease>().AsNoTracking().Where(r => r.EmploymentId == employmentId && r.Status == EarlySalaryCodes.Released).OrderBy(r => r.ReleaseDate).ThenBy(r => r.Id)
            .Select(r => new { Release = r, Balance = db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == r.Id).Sum(t => t.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(r => r.Balance > 0m).Select(r => (r.Release, r.Balance))];
    }

    public static async Task<decimal> BalanceAsync(HrmDbContext db, Guid releaseId, CancellationToken ct) =>
        await db.Set<EarlySalaryTransaction>().AsNoTracking().Where(t => t.ReleaseId == releaseId).SumAsync(t => (decimal?)t.Amount, ct).ConfigureAwait(false) ?? 0m;

    public static EarlySalaryTransaction Entry(Guid companyId, Guid releaseId, string kind, decimal amount, DateOnly date, Guid? runId, Guid? resultId, Guid? sourceId, DateTimeOffset now, Guid actor) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = companyId, ReleaseId = releaseId, Kind = kind, Amount = amount, TxnDate = date, PayRunId = runId, ResultId = resultId, SourceId = sourceId,
        CreatedAt = now, CreatedBy = actor,
    };

    // ================================================================== the early run

    /// <summary>
    /// Why an early run cannot lock now, or null: the pay group's switch is off (R-2099), or a regular or final-settlement run of the period is final for one of its people (R-2104). The period is held.
    /// </summary>
    public static async Task<string?> LockProblemAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        if (!await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == run.PayGroupId).Select(g => g.EarlyReleaseEnabled).FirstAsync(ct).ConfigureAwait(false))
        {
            return EarlySalaryRuns.SwitchedOff;
        }

        var late = await (from mine in db.Set<PayRunEmployee>().AsNoTracking()
                          join other in db.Set<PayRunEmployee>().AsNoTracking() on mine.EmploymentId equals other.EmploymentId
                          join r in db.Set<PayRun>().AsNoTracking() on other.PayRunId equals r.Id
                          where mine.PayRunId == run.Id && mine.Status != "excluded" && other.Status != "excluded" && r.PayPeriodId == run.PayPeriodId
                                && (r.Kind == PayRunKinds.Regular || r.Kind == PayRunKinds.FinalSettlement) && Final.Contains(r.Status)
                          select mine.Id).AnyAsync(ct).ConfigureAwait(false);
        return late ? EarlySalaryRuns.PeriodFinal : null;
    }

    /// <summary>At the lock of an early run (its status saved as locked first): its releases are released and the ledger opens with the amount paid, dated the release date. Answers how many.</summary>
    public static async Task<int> ReleaseAsync(HrmDbContext db, PayRun run, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var releases = await db.Set<EarlySalaryRelease>().Where(r => r.PayRunId == run.Id && r.Status == EarlySalaryCodes.Reserved).ToListAsync(ct).ConfigureAwait(false);
        var results = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id).ToDictionaryAsync(r => r.EmploymentId, r => r.Id, ct).ConfigureAwait(false);
        foreach (var release in releases)
        {
            release.Status = EarlySalaryCodes.Released;
            EmploymentApplier.Bump(release, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.AddRange(releases.Select(r => Entry(r.CompanyId, r.Id, EarlySalaryCodes.Paid, r.PaidAmount!.Value, r.ReleaseDate, run.Id, results[r.EmploymentId], null, now, user)));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return releases.Count;
    }

    /// <summary>Lets go of the run's reservations, of every employee or of the ones named (an exclusion before the review, a cancelled run).</summary>
    public static async Task CancelAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid>? employmentIds, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.EarlySalary)
        {
            return;
        }

        var rows = db.Set<EarlySalaryRelease>().Where(r => r.PayRunId == run.Id && r.Status == EarlySalaryCodes.Reserved);
        if (employmentIds is not null)
        {
            var ids = employmentIds.ToList();
            rows = rows.Where(r => ids.Contains(r.EmploymentId));
        }

        foreach (var release in await rows.ToListAsync(ct).ConfigureAwait(false))
        {
            release.Status = EarlySalaryCodes.Cancelled;
            EmploymentApplier.Bump(release, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public static EarlySalaryRelease New(PayRun run, Guid employmentId, DateOnly releaseDate, decimal? share, decimal? cap, Guid payment, Guid recovery, DateTimeOffset now, Guid user) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = run.CompanyId, EmploymentId = employmentId, PayRunId = run.Id, PayPeriodId = run.PayPeriodId, ReleaseDate = releaseDate, SharePercent = share, CapAmount = cap,
        PaymentComponentId = payment, RecoveryComponentId = recovery, CurrencyCode = run.CurrencyCode, Status = EarlySalaryCodes.Reserved, CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
    };

    /// <summary>The live release a result of an early run paid.</summary>
    public static Task<EarlySalaryRelease?> OfResultAsync(HrmDbContext db, PayResult result, CancellationToken ct) =>
        db.Set<EarlySalaryRelease>().FirstOrDefaultAsync(r => r.PayRunId == result.PayRunId && r.EmploymentId == result.EmploymentId && r.Status == EarlySalaryCodes.Released, ct);

    /// <summary>The reversal of an early result before payment (its reversal row saved first): the ledger takes the whole payment back and the release no longer counts.</summary>
    public static async Task ReverseAsync(HrmDbContext db, PayResult result, DateOnly date, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (await OfResultAsync(db, result, ct).ConfigureAwait(false) is not { } release)
        {
            return;
        }

        db.Add(Entry(release.CompanyId, release.Id, EarlySalaryCodes.ReversedEntry, -release.PaidAmount!.Value, date, release.PayRunId, result.Id, null, now, user));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        release.Status = EarlySalaryCodes.Reversed;
        EmploymentApplier.Bump(release, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // ================================================================== the run that pays the period

    /// <summary>
    /// How many people of a run that pays a period have results that no longer agree with the ledger (a release locked, reversed, recovered or given back since the calculation): the lock then sends
    /// the run back (cause <c>early_release_changed</c>). Only people with a balance now, or whose result took one off, are read, so a run without early payments costs two short queries.
    /// </summary>
    public static async Task<int> ChangedAsync(HrmDbContext db, PayRun run, DateOnly periodStart, CancellationToken ct)
    {
        if (run.Kind is not (PayRunKinds.Regular or PayRunKinds.Correction))
        {
            return 0;
        }

        var members = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status != "excluded").Select(e => e.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var due = (await DueAsync(db, members, run.PayPeriodId, periodStart, run.CurrencyCode, ct).ConfigureAwait(false)).ToLookup(d => d.EmploymentId);
        var took = await TookAsync(db, run, ct).ConfigureAwait(false);
        var people = due.Select(d => d.Key).Union(took).ToList();
        if (people.Count == 0)
        {
            return 0;
        }

        var changed = 0;
        foreach (var chunk in people.Chunk(500))
        {
            var ids = chunk.ToList();
            var stored = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && ids.Contains(e.EmploymentId)).Select(e => new { e.EmploymentId, e.Snapshot }).ToListAsync(ct).ConfigureAwait(false);
            foreach (var row in stored)
            {
                var snapshot = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(row.Snapshot));
                if (snapshot.InputsOnly)
                {
                    continue; // a correction run's employee paid only inputs takes nothing off
                }

                var used = snapshot.Inputs.Where(i => i.Provider == EarlySalaryRules.Provider).Select(i => (i.SourceId ?? Guid.Empty, i.Amount ?? 0m)).ToHashSet();
                if (!used.SetEquals(due[row.EmploymentId].Select(d => (d.ReleaseId, d.Balance))))
                {
                    changed++;
                }
            }
        }

        return changed;
    }

    /// <summary>The employees of the run with a line on a component that carries "already paid".</summary>
    private static Task<List<Guid>> TookAsync(HrmDbContext db, PayRun run, CancellationToken ct) =>
        (from l in db.Set<PayResultLine>().AsNoTracking()
         join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
         where r.PayRunId == run.Id && db.Set<EarlySalaryRelease>().Any(e => e.CompanyId == run.CompanyId && e.RecoveryComponentId == l.ComponentId)
         select r.EmploymentId).Distinct().ToListAsync(ct);

    /// <summary>
    /// At the lock of a regular or correction run (its status saved as locked first): what each result took off is entered as recovered, exactly as its trace says. Answers how many entries.
    /// </summary>
    public static async Task<int> RecoverAsync(HrmDbContext db, PayRun run, DateOnly date, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (run.Kind is not (PayRunKinds.Regular or PayRunKinds.Correction) || await TookAsync(db, run, ct).ConfigureAwait(false) is not { Count: > 0 } took)
        {
            return 0;
        }

        var traces = await (from t in db.Set<PayTrace>().AsNoTracking()
                            join r in db.Set<PayResult>().AsNoTracking() on t.ResultId equals r.Id
                            where r.PayRunId == run.Id && took.Contains(r.EmploymentId)
                            select new { r.Id, t.Trace }).ToListAsync(ct).ConfigureAwait(false);
        var entries = traces.SelectMany(t => TakenOf(t.Trace.RootElement).Where(e => e.Taken > 0m)
            .Select(e => Entry(run.CompanyId, e.ReleaseId, EarlySalaryCodes.Recovered, -e.Taken, date, run.Id, t.Id, null, now, user))).OrderBy(e => e.ReleaseId).ToList();
        db.AddRange(entries);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return entries.Count;
    }

    /// <summary>What a run took off is given back: every result of a reopened run, or one result that was reversed before payment. The recalculation or the correction run takes it off again.</summary>
    public static async Task ReturnAsync(HrmDbContext db, PayRun run, Guid? resultId, DateOnly date, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var taken = await db.Set<EarlySalaryTransaction>().AsNoTracking()
            .Where(t => t.PayRunId == run.Id && (t.Kind == EarlySalaryCodes.Recovered || t.Kind == EarlySalaryCodes.Returned) && (resultId == null || t.ResultId == resultId))
            .GroupBy(t => new { t.CompanyId, t.ReleaseId, t.ResultId }).Select(g => new { g.Key.CompanyId, g.Key.ReleaseId, g.Key.ResultId, Amount = -g.Sum(t => t.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        db.AddRange(taken.Where(t => t.Amount > 0m).OrderBy(t => t.ReleaseId).Select(t => Entry(t.CompanyId, t.ReleaseId, EarlySalaryCodes.Returned, t.Amount, date, run.Id, t.ResultId, null, now, user)));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>What a stored trace says its result took off for early payments (empty for a result without any).</summary>
    public static IReadOnlyList<EarlyTaken> TakenOf(JsonElement trace) =>
        trace.ValueKind == JsonValueKind.Object && trace.TryGetProperty("earlyReleases", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(e => new EarlyTaken(e.GetProperty("releaseId").GetGuid(),
                e.GetProperty("periodStart") is { ValueKind: JsonValueKind.String } p ? DateOnly.ParseExact(p.GetString()!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
                e.GetProperty("balance").GetDecimal(), e.GetProperty("taken").GetDecimal()))]
            : [];

    /// <summary>
    /// What each of the results took off for early payments, net of what was given back (R-2105): already paid, not a deduction of the month, so a reader of year-to-date figures takes it out of the
    /// deductions and adds it to the net. Results without any are left out.
    /// </summary>
    public static async Task<Dictionary<Guid, decimal>> TakenByResultAsync(HrmDbContext db, IReadOnlyCollection<Guid> resultIds, CancellationToken ct) =>
        await OffOf(db, [.. resultIds])
            .GroupBy(t => t.ResultId!.Value).Select(g => new { g.Key, Taken = -g.Sum(t => t.Amount) }).ToDictionaryAsync(x => x.Key, x => x.Taken, ct).ConfigureAwait(false);

    /// <summary>The same by the component the results' lines carry it on (a statement by component leaves these amounts out).</summary>
    public static async Task<Dictionary<Guid, decimal>> TakenByComponentAsync(HrmDbContext db, IReadOnlyCollection<Guid> resultIds, CancellationToken ct) =>
        await (from t in OffOf(db, [.. resultIds])
               join r in db.Set<EarlySalaryRelease>().AsNoTracking() on t.ReleaseId equals r.Id
               group t.Amount by r.RecoveryComponentId into g
               select new { g.Key, Taken = -g.Sum() }).ToDictionaryAsync(x => x.Key, x => x.Taken, ct).ConfigureAwait(false);

    private static IQueryable<EarlySalaryTransaction> OffOf(HrmDbContext db, List<Guid> resultIds) =>
        db.Set<EarlySalaryTransaction>().AsNoTracking().Where(t => t.ResultId != null && resultIds.Contains(t.ResultId.Value)
            && (t.Kind == EarlySalaryCodes.Recovered || t.Kind == EarlySalaryCodes.Returned || t.Kind == EarlySalaryCodes.SettlementRecovery));

    /// <summary>
    /// What the lock of a final-settlement run recovered from the leaver (R-2106): the settlement's line of each release, whole, entered on the ledger (its status saved as locked first).
    /// </summary>
    public static async Task<int> SettleAsync(HrmDbContext db, PayRun run, FinalSettlement settlement, IEnumerable<FinalSettlementLine> lines, DateOnly date, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var mine = lines.Where(l => l.Kind == EarlySalaryCodes.SettlementLine && l.SourceId is not null && l.Amount > 0m).OrderBy(l => l.SourceId).ToList();
        if (mine.Count == 0)
        {
            return 0;
        }

        var result = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id && r.EmploymentId == settlement.EmploymentId).Select(r => r.Id).FirstAsync(ct).ConfigureAwait(false);
        db.AddRange(mine.Select(l => Entry(run.CompanyId, l.SourceId!.Value, EarlySalaryCodes.SettlementRecovery, -l.Amount, date, run.Id, result, settlement.Id, now, user)));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return mine.Count;
    }
}

/// <summary>
/// Early payments as an open-item source (slice S1.82a Build item 11, R-2106; FR-XM-29): one item per release that is not balanced yet, so no leaver's settlement completes while money paid early is
/// still open. The detail names the release date; no amount is shown.
/// </summary>
internal sealed class EarlySalaryOpenItemSource(HrmDbContext db) : Erp.Hrm.Contracts.Separations.ISeparationOpenItemSource
{
    public string Code => EarlySalaryCodes.OpenItemSource;

    public async Task<IReadOnlyList<Erp.Hrm.Contracts.Separations.SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken) =>
        [.. (await EarlySalaryLedger.OpenAsync(db, employmentId, cancellationToken).ConfigureAwait(false)).Select(o => new Erp.Hrm.Contracts.Separations.SeparationOpenItem(Code, o.Release.Id.ToString(),
            "hrm.separation.open.early_salary", null, o.Release.ReleaseDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), null, true))];
}

/// <summary>
/// The balances a run that pays a period takes off (slice S1.82a Build item 6): this period's early release and those carried from earlier periods (named by <see cref="PayInputItem.PeriodStart"/>), as
/// amounts of the release's deduction component. The engine takes them last (<see cref="EarlySalaryRules.Take"/>); nothing is marked at the calculation, the lock posts the ledger. An early run's own
/// projection asks it too, as the regular run would, so a balance still carried is not paid out early again.
/// </summary>
internal sealed class EarlyReleaseInputProvider(HrmDbContext db) : IPayInputProvider
{
    public string Code => EarlySalaryRules.Provider;

    public bool Serves(string runKind, bool full) => full && runKind is (PayRunKinds.Regular or PayRunKinds.Correction);

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var currency = await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == request.PayGroupId).Select(g => g.CurrencyCode).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (currency is null)
        {
            return [];
        }

        return [.. (await EarlySalaryLedger.DueAsync(db, request.EmploymentIds, request.PayPeriodId, request.PeriodStart, currency, cancellationToken).ConfigureAwait(false))
            .Select(d => new PayInputItem(d.EmploymentId, EarlySalaryRules.Provider, EarlySalaryCodes.Source, d.ReleaseId, ComponentId: d.ComponentId, Amount: d.Balance,
                PeriodStart: d.PayPeriodId == request.PayPeriodId ? null : d.PeriodStart))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;
}
