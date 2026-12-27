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

/// <summary>A release with something still to be taken off: the balance, the deduction component it is taken with, its currency and its period; carried when that period ended before the run's begins.</summary>
internal sealed record EarlyBalance(Guid ReleaseId, Guid EmploymentId, Guid ComponentId, string CurrencyCode, DateOnly PeriodStart, bool Carried, decimal Balance);

/// <summary>
/// The early payments of some people as a run that pays a period sees them (R-2171, R-2172): what it takes off, and what it leaves out and says so with a warning: a balance in another currency
/// (<see cref="OtherCurrency"/>), or one whose own month is not final yet, which that month's run takes off first (<see cref="MonthOpen"/>).
/// </summary>
internal sealed record EarlyBalances(List<EarlyBalance> Due, HashSet<Guid> OtherCurrency, HashSet<Guid> MonthOpen);

/// <summary>
/// The ledger of early payments (slice S1.82a Build items 5 to 7 and 11; CR-201, R-2096 to R-2106; FR-XM-05, FR-XM-27, FR-XM-29). The balance of a release is the sum of its entries. Every write is
/// made in the caller's transaction, after the run it belongs to moved (the early run's lock, a period-paying run's lock, its reopen, a result's reversal, a settlement's lock, a write-off); the
/// database checks each entry again and never lets a balance go below zero.
/// </summary>
internal static class EarlySalaryLedger
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The database refused a ledger entry: the balance changed since it was read (constraint of <c>hrm.tg_early_salary_transactions_rules</c>).</summary>
    public static bool BalanceChanged(DbUpdateException e) => e.InnerException is Npgsql.PostgresException { ConstraintName: "ck_early_salary_transactions_balance" };

    /// <summary>
    /// The locks that decide a person's month (the early run's, its reversal's and the regular or final-settlement run's) never pass each other (R-2104). The pay period comes first, as the close
    /// and a reversal take it, and the company's early payments second: every path in this order, so no two wait for each other (R-2176, review S1.82 N5). An early run or its reversal holds
    /// the early payments alone, every other run shares them, because the person's month may be paid by a run of another pay group (R-2171).
    /// </summary>
    public static async Task HoldPeriodAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_periods where id = {run.PayPeriodId} for no key update", ct).ConfigureAwait(false);
        var key = "hrm.early_salary:" + run.CompanyId.ToString("D");
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({key}, 0))", ct).ConfigureAwait(false);
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a run of the period may take off for the employees, compared by dates and never by pay group (R-2171): a release whose period shares a day with this one is this month's, an earlier one is
    /// carried, oldest first, once its own month is final (R-2172). Only the run's currency is taken; what is left out is answered too, so the run can say so.
    /// </summary>
    public static async Task<EarlyBalances> BalancesAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, DateOnly periodStart, DateOnly periodEnd, string currency, CancellationToken ct)
    {
        var ids = employmentIds.ToList();
        var open = await (from r in db.Set<EarlySalaryRelease>().AsNoTracking()
                          where ids.Contains(r.EmploymentId) && r.Status == EarlySalaryCodes.Released && r.PeriodStart <= periodEnd
                          let balance = db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == r.Id).Sum(t => t.Amount)
                          where balance > 0m
                          orderby r.EmploymentId, r.PeriodStart, r.Id
                          select new EarlyBalance(r.Id, r.EmploymentId, r.RecoveryComponentId, r.CurrencyCode, r.PeriodStart, r.PeriodEnd < periodStart, balance)).ToListAsync(ct).ConfigureAwait(false);
        var carried = open.Where(b => b.Carried).Select(b => b.ReleaseId).ToList();
        var final = carried.Count == 0 ? [] : (await FinalMonths(db).Where(r => carried.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        bool Takes(EarlyBalance b) => b.CurrencyCode == currency && (!b.Carried || final.Contains(b.ReleaseId));
        return new EarlyBalances([.. open.Where(Takes)], [.. open.Where(b => b.CurrencyCode != currency).Select(b => b.EmploymentId)],
            [.. open.Where(b => b.CurrencyCode == currency && !Takes(b)).Select(b => b.EmploymentId)]);
    }

    public static async Task<List<EarlyBalance>> DueAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, DateOnly periodStart, DateOnly periodEnd, string currency, CancellationToken ct) =>
        (await BalancesAsync(db, employmentIds, periodStart, periodEnd, currency, ct).ConfigureAwait(false)).Due;

    /// <summary>The releases whose own month is final: its period is closed, its regular run is final, or a final regular run of another pay group paid the person for a day of it.</summary>
    private static IQueryable<EarlySalaryRelease> FinalMonths(HrmDbContext db) => db.Set<EarlySalaryRelease>().AsNoTracking().Where(r =>
        db.Set<PayPeriod>().Any(p => p.Id == r.PayPeriodId && p.Status == "closed")
        || db.Set<PayRun>().Any(x => x.PayPeriodId == r.PayPeriodId && x.Kind == PayRunKinds.Regular && Final.Contains(x.Status))
        || (from e in db.Set<PayRunEmployee>()
            join x in db.Set<PayRun>() on e.PayRunId equals x.Id
            join p in db.Set<PayPeriod>() on x.PayPeriodId equals p.Id
            where e.EmploymentId == r.EmploymentId && e.Status != "excluded" && x.Kind == PayRunKinds.Regular && Final.Contains(x.Status) && p.StartDate <= r.PeriodEnd && p.EndDate >= r.PeriodStart
            select e.Id).Any());

    /// <summary>The people a regular or final-settlement run that is final already paid for a day of the period, whatever its pay group (R-2104, R-2171).</summary>
    public static IQueryable<Guid> PaidForDaysOf(HrmDbContext db, DateOnly periodStart, DateOnly periodEnd) =>
        from e in db.Set<PayRunEmployee>().AsNoTracking()
        join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
        join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
        where e.Status != "excluded" && (r.Kind == PayRunKinds.Regular || r.Kind == PayRunKinds.FinalSettlement) && Final.Contains(r.Status) && p.StartDate <= periodEnd && p.EndDate >= periodStart
        select e.EmploymentId;

    /// <summary>Every balance of one employment, whatever its period (a leaver's clearance and settlement).</summary>
    public static async Task<List<(EarlySalaryRelease Release, decimal Balance)>> OpenAsync(HrmDbContext db, Guid employmentId, CancellationToken ct)
    {
        var rows = await db.Set<EarlySalaryRelease>().AsNoTracking().Where(r => r.EmploymentId == employmentId && r.Status == EarlySalaryCodes.Released).OrderBy(r => r.ReleaseDate).ThenBy(r => r.Id)
            .Select(r => new { Release = r, Balance = db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == r.Id).Sum(t => t.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(r => r.Balance > 0m).Select(r => (r.Release, r.Balance))];
    }

    /// <summary>Whether an early payment ties the person to this employment: one not balanced yet, or one reserved in an early run that is not locked (review M5, R-2179c).</summary>
    public static Task<bool> HoldsAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        db.Set<EarlySalaryRelease>().AsNoTracking().AnyAsync(r => r.EmploymentId == employmentId && (r.Status == EarlySalaryCodes.Reserved
            || (r.Status == EarlySalaryCodes.Released && db.Set<EarlySalaryTransaction>().Where(t => t.ReleaseId == r.Id).Sum(t => t.Amount) > 0m)), ct);

    /// <summary>The people named whose move to another company is recorded, whether its day has come or not (R-2179c); one still waiting for its approval is not, because the approval asks again.</summary>
    public static async Task<HashSet<Guid>> MovingAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct) =>
        [.. await Moves(db, employmentIds).Select(e => e.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false)];

    /// <summary>The recorded moves; the effective date is the first day in the other company.</summary>
    private static IQueryable<EmploymentEvent> Moves(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds) => db.Set<EmploymentEvent>().AsNoTracking()
        .Where(e => employmentIds.Contains(e.EmploymentId) && e.Kind == EmploymentApplier.SeparationKind && e.ReasonCode == TransferApplier.SeparationReason && (e.Status == "approved" || e.Status == "effective"));

    /// <summary>
    /// The people named whose move to another company is recorded and of whom the run, before its lock, leaves a part of an early payment open that no later payroll of this company can take off (S1.92, R-2353): a
    /// month reopened after the move that came out lower. Payroll is told before it locks. While a day before the move can still be paid here, the payroll of that day takes the rest off and nobody is named
    /// (review S1.92 M1, R-2780).
    /// </summary>
    public static async Task<List<Guid>> LeftAfterMoveAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var moves = await Moves(db, employmentIds).GroupBy(e => e.EmploymentId).Select(g => new { g.Key, Day = g.Min(e => e.EffectiveDate) }).ToDictionaryAsync(x => x.Key, x => x.Day, ct).ConfigureAwait(false);
        var moving = moves.Keys.ToList();
        if (moving.Count == 0)
        {
            return [];
        }

        var open = await (from r in db.Set<EarlySalaryRelease>().AsNoTracking()
                          join t in db.Set<EarlySalaryTransaction>().AsNoTracking() on r.Id equals t.ReleaseId
                          where moving.Contains(r.EmploymentId) && r.Status == EarlySalaryCodes.Released
                          group t by r.EmploymentId into g
                          select new { g.Key, Balance = g.Sum(t => t.Amount) }).Where(x => x.Balance > 0m).ToDictionaryAsync(x => x.Key, x => x.Balance, ct).ConfigureAwait(false);
        if (open.Count == 0)
        {
            return [];
        }

        var lines = await LinesByRunsAsync(db, [run.Id], ct).ConfigureAwait(false);
        var results = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id && open.Keys.Contains(r.EmploymentId)).Select(r => new { r.Id, r.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        var taken = results.GroupBy(r => r.EmploymentId).ToDictionary(g => g.Key, g => g.Sum(r => lines.GetValueOrDefault(r.Id)?.Sum(l => l.Amount) ?? 0m));
        var left = open.Where(x => x.Value > taken.GetValueOrDefault(x.Key)).Select(x => x.Key).ToList();
        if (left.Count == 0)
        {
            return left;
        }

        // The days after this run's period that no payroll of this company pays any more: another final run paid the person for them, or the month of the group the person is in on that day is closed or locked, or
        // they are in no pay group that day (review S1.92 L1, R-2781: the run's own group is not asked, the person may have changed it).
        var end = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.EndDate).FirstAsync(ct).ConfigureAwait(false);
        var groups = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => left.Contains(a.EmploymentId) && (a.ValidTo == null || a.ValidTo > end))
            .Select(a => new { a.EmploymentId, a.PayGroupId, Start = a.ValidFrom, End = a.ValidTo }).ToListAsync(ct).ConfigureAwait(false);
        var groupIds = groups.Where(g => g.PayGroupId is not null).Select(g => g.PayGroupId!.Value).Distinct().ToList();
        var closed = (await db.Set<PayPeriod>().AsNoTracking().Where(p => groupIds.Contains(p.PayGroupId) && p.EndDate > end
                && (p.Status == "closed" || db.Set<PayRun>().Any(r => r.PayPeriodId == p.Id && r.Kind == PayRunKinds.Regular && Final.Contains(r.Status))))
            .Select(p => new { p.PayGroupId, p.StartDate, p.EndDate }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(p => p.PayGroupId, p => (p.StartDate, p.EndDate));
        var over = groups.SelectMany(g =>
        {
            var last = g.End?.AddDays(-1) ?? DateOnly.MaxValue.AddDays(-1);
            return g.PayGroupId is not { } group
                ? [(g.EmploymentId, Span: (g.Start, last))]
                : closed[group].Where(p => p.StartDate <= last && p.EndDate >= g.Start).Select(p => (g.EmploymentId, Span: (p.StartDate > g.Start ? p.StartDate : g.Start, p.EndDate < last ? p.EndDate : last)));
        }).ToLookup(x => x.EmploymentId, x => x.Span);
        var paid = (await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                           join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                           join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                           where left.Contains(e.EmploymentId) && e.Status != "excluded" && (r.Kind == PayRunKinds.Regular || r.Kind == PayRunKinds.FinalSettlement) && Final.Contains(r.Status) && p.EndDate > end
                           select new { e.EmploymentId, p.StartDate, p.EndDate }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(x => x.EmploymentId, x => (x.StartDate, x.EndDate));
        return [.. left.Where(id => !EarlySalaryRules.DayLeft(end, moves[id], [.. over[id], .. paid[id]]))];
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
    /// Why an early run cannot lock now, or null: the pay group's switch is off (R-2099), its period was closed (R-2173), or a regular or final-settlement run of the same days is final for one of its
    /// people (R-2104, R-2171). The company's early payments and the period are held.
    /// </summary>
    public static async Task<string?> LockProblemAsync(HrmDbContext db, PayRun run, PayPeriod period, CancellationToken ct)
    {
        if (!await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == run.PayGroupId).Select(g => g.EarlyReleaseEnabled).FirstAsync(ct).ConfigureAwait(false))
        {
            return EarlySalaryRuns.SwitchedOff;
        }

        if (period.Status == "closed")
        {
            return Engine.PayRunService.PeriodClosed;
        }

        var paid = PaidForDaysOf(db, period.StartDate, period.EndDate);
        return await db.Set<PayRunEmployee>().AsNoTracking().AnyAsync(e => e.PayRunId == run.Id && e.Status != "excluded" && paid.Contains(e.EmploymentId), ct).ConfigureAwait(false)
            ? EarlySalaryRuns.PeriodFinal : null;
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

    public static EarlySalaryRelease New(PayRun run, PayPeriod period, Guid employmentId, DateOnly releaseDate, decimal? share, decimal? cap, Guid payment, Guid recovery, DateTimeOffset now, Guid user) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = run.CompanyId, EmploymentId = employmentId, PayRunId = run.Id, PayPeriodId = period.Id, PeriodStart = period.StartDate, PeriodEnd = period.EndDate, ReleaseDate = releaseDate, SharePercent = share, CapAmount = cap,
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
    public static async Task<int> ChangedAsync(HrmDbContext db, PayRun run, PayPeriod period, CancellationToken ct)
    {
        if (run.Kind is not (PayRunKinds.Regular or PayRunKinds.Correction))
        {
            return 0;
        }

        var members = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status != "excluded").Select(e => e.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var due = (await DueAsync(db, members, period.StartDate, period.EndDate, run.CurrencyCode, ct).ConfigureAwait(false)).ToLookup(d => d.EmploymentId);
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

    /// <summary>The same for every result of the runs (a company's month is too long a list of results to name).</summary>
    public static async Task<Dictionary<Guid, decimal>> TakenByRunsAsync(HrmDbContext db, List<Guid> runIds, CancellationToken ct) =>
        await db.Set<EarlySalaryTransaction>().AsNoTracking().Where(t => t.ResultId != null && t.PayRunId != null && runIds.Contains(t.PayRunId.Value)
                && (t.Kind == EarlySalaryCodes.Recovered || t.Kind == EarlySalaryCodes.Returned || t.Kind == EarlySalaryCodes.SettlementRecovery))
            .GroupBy(t => t.ResultId!.Value).Select(g => new { g.Key, Taken = -g.Sum(t => t.Amount) }).ToDictionaryAsync(x => x.Key, x => x.Taken, ct).ConfigureAwait(false);

    /// <summary>
    /// What each result of the runs takes off for early payments, read from its lines, so a run that is not locked yet answers too (R-2177). The engine keeps a component that carries "already paid"
    /// for nothing else in the same result.
    /// </summary>
    public static async Task<Dictionary<Guid, (Guid ComponentId, decimal Amount)[]>> LinesByRunsAsync(HrmDbContext db, List<Guid> runIds, CancellationToken ct) =>
        (await (from l in db.Set<PayResultLine>().AsNoTracking()
                join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                where runIds.Contains(r.PayRunId)
                      && db.Set<EarlySalaryRelease>().Any(e => e.EmploymentId == r.EmploymentId && e.Status == EarlySalaryCodes.Released && e.RecoveryComponentId == l.ComponentId)
                group l by new { l.ResultId, l.ComponentId } into g
                select new { g.Key.ResultId, g.Key.ComponentId, Amount = g.Sum(l => l.Amount) }).ToListAsync(ct).ConfigureAwait(false))
        .GroupBy(x => x.ResultId).ToDictionary(g => g.Key, g => g.Select(x => (x.ComponentId, x.Amount)).ToArray());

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

        return [.. (await EarlySalaryLedger.DueAsync(db, request.EmploymentIds, request.PeriodStart, request.PeriodEnd, currency, cancellationToken).ConfigureAwait(false))
            .Select(d => new PayInputItem(d.EmploymentId, EarlySalaryRules.Provider, EarlySalaryCodes.Source, d.ReleaseId, ComponentId: d.ComponentId, Amount: d.Balance,
                PeriodStart: d.Carried ? d.PeriodStart : null))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;
}
