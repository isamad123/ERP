using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.LoanTransfer;
using Erp.Hrm.Infrastructure.Payroll.Stages;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// An open account of somebody who moved: the move away from its company, where it stands, the account in the new company when there is one, and the day of the entries. <paramref name="Arrival"/> is the move into
/// <paramref name="To"/>: another one when the person moved on and the fund with them (R-2653).
/// </summary>
internal sealed record FundTransferItem(ProvidentFundAccount Account, Employment From, Employment To, EmploymentEvent Separation, EmploymentEvent Arrival, string State, ProvidentFundAccount? Target, decimal Balance, DateOnly? On);

/// <summary>
/// The provident fund of a person who moves to another company of the group (slice S1.83f, FR-XM-30, FR-HRM-CMP-04; the approved design of <c>hrm.provident_fund_accounts</c>): the old account closes with a
/// <c>transfer_out</c> entry of its whole balance and the new one opens with the same balance as <c>transfer_in</c>. Both entries name the move as their source, so the ledger refuses a second one, and
/// nothing written before is changed (FR-XM-05). It moves once every payroll of the first company that holds the person is paid (R-2561) and no salary there is held, unpaid or reversed (R-2651). What the
/// design does not say is never guessed: such an account stays with its reason, for HR (R-2562).
/// </summary>
internal static class FundTransfers
{
    public const string Source = "hrm.provident_fund_transfer";

    private const string Scheme = "contribution_scheme";
    private const string FundPurpose = "provident_fund";

    /// <summary>The open accounts whose employment ended with a move to another company.</summary>
    public static IQueryable<ProvidentFundAccount> Waiting(HrmDbContext db) =>
        db.Set<ProvidentFundAccount>().Where(a => a.Status == "active" && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.Status == "separated")
                                                  && db.Set<Employment>().Any(next => next.PreviousEmploymentId == a.EmploymentId));

    /// <summary>Where an open account stands; null when its employment did not end with a move to another company.</summary>
    public static async Task<FundTransferItem?> PlanAsync(HrmDbContext db, IHeldChanges held, ProvidentFundAccount account, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (await LoanTransfers.FindAsync(db, account.EmploymentId, ct).ConfigureAwait(false) is not var (from, to, separation) || from.Id != account.EmploymentId)
        {
            return null;
        }

        // The company where the fund is now: when the person moved on from there and took that fund along already, this balance follows them (R-2653).
        var (arrival, kept) = (separation, TransferApplier.CarryOver(separation)?.Service == "keep");
        var there = await AccountAsync(db, to.Id, account.SchemeCode, ct).ConfigureAwait(false);
        var seen = new HashSet<Guid> { from.Id, to.Id };
        while (there is { Status: "closed" } && await FundLedger.MovedAsync(db, there.Id, ct).ConfigureAwait(false)
               && await LoanTransfers.FindAsync(db, to.Id, ct).ConfigureAwait(false) is var (step, next, onward) && step.Id == to.Id && seen.Add(next.Id))
        {
            (to, arrival, kept) = (next, onward, kept && TransferApplier.CarryOver(onward)?.Service == "keep");
            there = await AccountAsync(db, to.Id, account.SchemeCode, ct).ConfigureAwait(false);
        }

        var waiting = (await held.PendingAsync(FundEvents.EntryKind, account.Id, ct).ConfigureAwait(false)).Count > 0
            || (await held.PendingAsync(FundEvents.EntryKind, account.CompanyId, ct).ConfigureAwait(false)).Count > 0; // a profit allocation of the company counts this balance
        var (lastDay, first) = (separation.EffectiveDate.AddDays(-1), arrival.EffectiveDate);
        var balance = await FundLedger.BalanceAsync(db, account.Id, ct).ConfigureAwait(false);
        var last = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == account.Id).MaxAsync(t => (DateOnly?)t.EntryDate, ct).ConfigureAwait(false);
        var months = await MonthsAsync(db, from.Id, lastDay, ct).ConfigureAwait(false);
        var on = balance > 0m
            ? FundTransferRules.DateOf(first, last, there?.OpenedOn, months, await MonthsAsync(db, to.Id, first, ct).ConfigureAwait(false))
            : FundTransferRules.DateOf(separation.EffectiveDate, last, null); // it only closes: no entry, so no month is asked
        var natural = FundTransferRules.DateOf(first, last, there?.OpenedOn);
        var state = FundTransferRules.Decide(new FundTransferFacts(balance <= 0m, kept,
            await PayrollPaidAsync(db, from.Id, lastDay, ct).ConfigureAwait(false),
            !await SalaryOpenAsync(db, from.Id, ct).ConfigureAwait(false),
            waiting, account.CurrencyCode.Trim(),
            await HasSchemeAsync(db, to.CompanyId, account.SchemeCode, first, ct).ConfigureAwait(false),
            there?.CurrencyCode.Trim() ?? await PayCurrencyAsync(db, to.Id, first, ct).ConfigureAwait(false),
            there?.Status,
            on is { } day && (balance <= 0m || day == natural || day <= today))); // a day moved on past a closed month is waited for
        return new FundTransferItem(account, from, to, separation, arrival, state, there, balance, on);
    }

    private static Task<ProvidentFundAccount?> AccountAsync(HrmDbContext db, Guid employmentId, string scheme, CancellationToken ct) =>
        db.Set<ProvidentFundAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.EmploymentId == employmentId && a.SchemeCode == scheme, ct);

    /// <summary>The pay periods of the pay group the person has on the day, from the one that holds it on; none without a pay group.</summary>
    private static async Task<IReadOnlyList<FundMonth>> MonthsAsync(HrmDbContext db, Guid employmentId, DateOnly day, CancellationToken ct) =>
        await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
               join p in db.Set<PayPeriod>().AsNoTracking() on a.PayGroupId equals (Guid?)p.PayGroupId
               where a.EmploymentId == employmentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day) && p.EndDate >= day
               orderby p.StartDate
               select new FundMonth(p.StartDate, p.EndDate, p.Status == "closed")).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Whether a salary the first company worked out for the person can still be reversed or come once more, although its run counts as paid (R-2651): it is held, or released and not yet paid, or it was reversed
    /// and no correction pays it yet. A closed run or period takes no reversal and no correction any more, so then there is nothing to wait for.
    /// </summary>
    private static async Task<bool> SalaryOpenAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        await (from h in db.Set<SalaryHold>().AsNoTracking()
               join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
               where h.EmploymentId == employmentId && h.Status != "released_paid" && r.Status != "cancelled" && r.Status != "closed"
                     // Reversed: the hold holds nothing any more; whether a correction pays the month is asked below (R-2658).
                     && !db.Set<PayResultReversal>().Any(v => db.Set<PayResult>().Any(x => x.Id == v.ResultId && x.PayRunId == r.Id && x.EmploymentId == employmentId))
                     && !db.Set<PaymentLine>().Any(l => l.Status == "paid" && db.Set<PayResult>().Any(x => x.Id == l.ResultId && x.PayRunId == r.Id && x.EmploymentId == employmentId))
               select h.Id).AnyAsync(ct).ConfigureAwait(false)
        || await (from x in db.Set<PayResult>().AsNoTracking()
                  join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                  join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                  where x.EmploymentId == employmentId && r.Kind != Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary && p.Status != "closed" && db.Set<PayResultReversal>().Any(v => v.ResultId == x.Id)
                        && !db.Set<PayResult>().Any(c => c.CorrectsResultId == x.Id && db.Set<PayRun>().Any(cr => cr.Id == c.PayRunId && cr.Status != "cancelled"))
                  select x.Id).AnyAsync(ct).ConfigureAwait(false);

    /// <summary>Moves one account in the caller's transaction when it is due; the account row is held first, so an entry, a withdrawal or a second run is before or after, never in between.</summary>
    public static async Task<FundTransferItem?> FollowAsync(HrmDbContext db, IHeldChanges held, EmploymentApplier days, Guid accountId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        await FundLedger.LockAsync(db, accountId, ct).ConfigureAwait(false);
        var account = await Waiting(db).FirstOrDefaultAsync(a => a.Id == accountId, ct).ConfigureAwait(false);
        if (account is null || await PlanAsync(db, held, account, await days.TodayAsync(account.CompanyId, now, ct).ConfigureAwait(false), ct).ConfigureAwait(false) is not { } item)
        {
            return null;
        }

        if (item.State == FundTransferStates.Due)
        {
            await MoveAsync(db, item, now, actor, ct).ConfigureAwait(false);
        }

        return item;
    }

    private static async Task MoveAsync(HrmDbContext db, FundTransferItem item, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var (old, to, separation, balance, date) = (item.Account, item.To, item.Separation, item.Balance, item.On!.Value);
        if (item.Target is { } there)
        {
            await FundLedger.LockAsync(db, there.Id, ct).ConfigureAwait(false); // closed meanwhile: the ledger refuses the entry, and the next run looks again
        }

        var moved = item.Arrival.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (balance > 0m)
        {
            var account = item.Target ?? new ProvidentFundAccount
            {
                Id = Guid.CreateVersion7(now), CompanyId = to.CompanyId, EmploymentId = to.Id, SchemeCode = old.SchemeCode, OpenedOn = item.Arrival.EffectiveDate, CurrencyCode = old.CurrencyCode, Status = "active",
                CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
            };
            if (item.Target is null)
            {
                db.Add(account);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            db.Add(FundLedger.Entry(old, FundRules.KindTransferOut, -balance, date, Source, separation.Id, $"{item.To.EmployeeNo}, {moved}", now, actor));
            db.Add(FundLedger.Entry(account, FundRules.KindTransferIn, balance, date, Source, separation.Id, $"{item.From.EmployeeNo}, {moved}", now, actor));
            foreach (var (a, direction) in new[] { (old, "out"), (account, "in") })
            {
                db.Add(new OutboxMessage
                {
                    Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = FundEvents.Transferred, AggregateType = FundEvents.AccountAggregate, AggregateId = a.Id,
                    Payload = JsonSerializer.SerializeToDocument(new
                    {
                        accountId = a.Id, companyId = a.CompanyId, schemeCode = a.SchemeCode, direction, amount = balance, currencyCode = a.CurrencyCode.Trim(), entryDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), movedOn = moved,
                    }, JsonSerializerOptions.Web),
                    Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the entries before the close: the ledger reads the account as it is
        }

        old.Status = "closed";
        old.ClosedOn = date;
        EmploymentApplier.Bump(old, now, actor);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether every payroll of the first company that holds the person is paid, the one of the last day among them (R-2561): until a run is paid its payslip can be reversed or the run opened again, and the
    /// contribution taken back from the account.
    /// </summary>
    private static async Task<bool> PayrollPaidAsync(HrmDbContext db, Guid employmentId, DateOnly lastDay, CancellationToken ct)
    {
        var runs = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                          join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                          where e.EmploymentId == employmentId && r.Status != "cancelled" && e.Status != "excluded"
                          select r).ToListAsync(ct).ConfigureAwait(false);
        if (runs.Any(r => r.Status != "closed" && !PayRunStages.Facts(r).Paid))
        {
            return false;
        }

        var period = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                            join p in db.Set<PayPeriod>().AsNoTracking() on a.PayGroupId equals (Guid?)p.PayGroupId
                            where a.EmploymentId == employmentId && a.ValidFrom <= lastDay && (a.ValidTo == null || a.ValidTo > lastDay) && p.StartDate <= lastDay && p.EndDate >= lastDay
                            select new { p.Id, p.Status }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return period is null || period.Status == "closed" || runs.Any(r => r.PayPeriodId == period.Id && PayRunKindsThatPayThePeriod.Contains(r.Kind));
    }

    private static readonly string[] PayRunKindsThatPayThePeriod = [Erp.Hrm.Contracts.Payroll.PayRunKinds.Regular, Erp.Hrm.Contracts.Payroll.PayRunKinds.FinalSettlement];

    /// <summary>Whether the company has a provident fund scheme with the code in force on the day (a scheme is a <c>contribution_scheme</c> policy; its code is the account's).</summary>
    private static async Task<bool> HasSchemeAsync(HrmDbContext db, Guid companyId, string code, DateOnly day, CancellationToken ct)
    {
        var versions = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                              join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                              where p.CompanyId == companyId && p.PolicyType == Scheme && p.Code == code && v.Status == "active" && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day)
                              select v.Parameters).ToListAsync(ct).ConfigureAwait(false);
        return versions.Any(v => v.RootElement.TryGetProperty("purpose", out var purpose) && purpose.GetString() == FundPurpose);
    }

    /// <summary>The currency the new company pays the person in, and so contributes in; null without a pay group.</summary>
    public static async Task<string?> PayCurrencyAsync(HrmDbContext db, Guid employmentId, DateOnly day, CancellationToken ct) =>
        (await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                join g in db.Set<PayGroup>().AsNoTracking() on a.PayGroupId equals (Guid?)g.Id
                where a.EmploymentId == employmentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day)
                select g.CurrencyCode).FirstOrDefaultAsync(ct).ConfigureAwait(false))?.Trim();
}

/// <summary>
/// The daily job <c>hrm.fund_transfer_daily</c> (S1.83f, R-2560): every open fund account of somebody who moved to another company of the group moves as soon as nothing stands in the way; HR is told once
/// for each reason that needs a person. Running it again changes nothing. Each account stands on a savepoint: one that fails stops nobody else and is tried again the next day.
/// </summary>
internal sealed class FundTransferJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.fund_transfer_daily";
    private const string Savepoint = "fund_transfer";
    private const int Chunk = 25; // an account stays held until the chunk is saved

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var held = job.Services.GetRequiredService<IHeldChanges>();
        Guid? after = null;
        int moved = 0, staying = 0;
        var failed = new List<string>();
        while (true)
        {
            var (start, read) = (after, 0);
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var owned = db;
                var days = ActivatorUtilities.CreateInstance<EmploymentApplier>(job.Services, db); // each company's own day
                var tx = (await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false))!;
                var query = FundTransfers.Waiting(db).AsNoTracking();
                if (start is { } cursor)
                {
                    query = query.Where(a => a.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(a => a.Id).Take(Chunk).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                foreach (var id in page)
                {
                    after = id;
                    await tx.CreateSavepointAsync(Savepoint, ct).ConfigureAwait(false);
                    try
                    {
                        var item = await FundTransfers.FollowAsync(db, held, days, id, context.Now, context.Actor, ct).ConfigureAwait(false);
                        moved += item?.State == FundTransferStates.Due ? 1 : 0;
                        if (item is not null && item.State != FundTransferStates.Due)
                        {
                            staying++;
                            await TellAsync(db, item, context.Now, context.Actor, ct).ConfigureAwait(false);
                        }

                        await tx.ReleaseSavepointAsync(Savepoint, ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when ((e as PostgresException ?? e.InnerException as PostgresException) is { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation })
                    {
                        var p = (e as PostgresException ?? e.InnerException as PostgresException)!;
                        await tx.RollbackToSavepointAsync(Savepoint, ct).ConfigureAwait(false);
                        db.ChangeTracker.Clear();
                        failed.Add($"{id}: {p.SqlState} {p.ConstraintName}".TrimEnd()); // the database's code and constraint, nothing of the row
                    }
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < Chunk)
            {
                break;
            }
        }

        foreach (var failure in failed.Take(100))
        {
            await job.LogAsync("warning", $"the fund account {failure} did not move; tried again tomorrow", cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"fund accounts moved {moved}, staying {staying}, moves that failed {failed.Count}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tells HR of an account a person has to decide on, once for each reason; no amount and no name (GHR-06).</summary>
    private static async Task TellAsync(HrmDbContext db, FundTransferItem item, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        if (!FundTransferStates.NeedPerson.Contains(item.State)
            || (await db.Set<OutboxMessage>().AsNoTracking().Where(m => m.EventType == FundEvents.TransferWaiting && m.AggregateId == item.Account.Id).Select(m => m.Payload).ToListAsync(ct).ConfigureAwait(false))
                .Any(p => p.RootElement.TryGetProperty("reason", out var r) && r.GetString() == item.State))
        {
            return;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = FundEvents.TransferWaiting, AggregateType = FundEvents.AccountAggregate, AggregateId = item.Account.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["employee_no"] = item.From.EmployeeNo, ["company_id"] = item.From.CompanyId, ["scheme"] = item.Account.SchemeCode, ["reason"] = item.State, ["link"] = "/payroll/fund",
            }),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
