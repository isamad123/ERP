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

/// <summary>An open account of somebody who moved: the move, where it stands, and the account in the new company when there is one.</summary>
internal sealed record FundTransferItem(ProvidentFundAccount Account, Employment From, Employment To, EmploymentEvent Separation, string State, ProvidentFundAccount? Target);

/// <summary>
/// The provident fund of a person who moves to another company of the group (slice S1.83f, FR-XM-30, FR-HRM-CMP-04; the approved design of <c>hrm.provident_fund_accounts</c>): the old account closes with a
/// <c>transfer_out</c> entry of its whole balance and the new one opens with the same balance as <c>transfer_in</c>. Both entries name the move as their source, so the ledger refuses a second one, and
/// nothing written before is changed (FR-XM-05). It moves once every payroll of the first company that holds the person is paid (R-2561). What the design does not say is never guessed: such an account stays
/// with its reason, for HR (R-2562).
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
    public static async Task<FundTransferItem?> PlanAsync(HrmDbContext db, IHeldChanges held, ProvidentFundAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (await LoanTransfers.FindAsync(db, account.EmploymentId, ct).ConfigureAwait(false) is not var (from, to, separation) || from.Id != account.EmploymentId)
        {
            return null;
        }

        var there = await db.Set<ProvidentFundAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.EmploymentId == to.Id && a.SchemeCode == account.SchemeCode, ct).ConfigureAwait(false);
        var waiting = (await held.PendingAsync(FundEvents.EntryKind, account.Id, ct).ConfigureAwait(false)).Count > 0
            || (await held.PendingAsync(FundEvents.EntryKind, account.CompanyId, ct).ConfigureAwait(false)).Count > 0; // a profit allocation of the company counts this balance
        var state = FundTransferRules.Decide(new FundTransferFacts(
            TransferApplier.CarryOver(separation)?.Service == "keep",
            await PayrollPaidAsync(db, from.Id, separation.EffectiveDate.AddDays(-1), ct).ConfigureAwait(false),
            waiting, account.CurrencyCode.Trim(),
            await HasSchemeAsync(db, to.CompanyId, account.SchemeCode, separation.EffectiveDate, ct).ConfigureAwait(false),
            there?.CurrencyCode.Trim() ?? await PayCurrencyAsync(db, to.Id, separation.EffectiveDate, ct).ConfigureAwait(false),
            there?.Status));
        return new FundTransferItem(account, from, to, separation, state, there);
    }

    /// <summary>Moves one account in the caller's transaction when it is due; the account row is held first, so an entry, a withdrawal or a second run is before or after, never in between.</summary>
    public static async Task<FundTransferItem?> FollowAsync(HrmDbContext db, IHeldChanges held, Guid accountId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        await FundLedger.LockAsync(db, accountId, ct).ConfigureAwait(false);
        var account = await Waiting(db).FirstOrDefaultAsync(a => a.Id == accountId, ct).ConfigureAwait(false);
        if (account is null || await PlanAsync(db, held, account, ct).ConfigureAwait(false) is not { } item)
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
        var (old, to, separation) = (item.Account, item.To, item.Separation);
        if (item.Target is { } there)
        {
            await FundLedger.LockAsync(db, there.Id, ct).ConfigureAwait(false);
        }

        var balance = await FundLedger.BalanceAsync(db, old.Id, ct).ConfigureAwait(false);
        var last = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == old.Id).MaxAsync(t => (DateOnly?)t.EntryDate, ct).ConfigureAwait(false);
        var date = FundTransferRules.DateOf(separation.EffectiveDate, last, item.Target?.OpenedOn);
        if (balance > 0m)
        {
            var account = item.Target ?? new ProvidentFundAccount
            {
                Id = Guid.CreateVersion7(now), CompanyId = to.CompanyId, EmploymentId = to.Id, SchemeCode = old.SchemeCode, OpenedOn = separation.EffectiveDate, CurrencyCode = old.CurrencyCode, Status = "active",
                CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
            };
            if (item.Target is null)
            {
                db.Add(account);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            db.Add(FundLedger.Entry(old, FundRules.KindTransferOut, -balance, date, Source, separation.Id, item.To.EmployeeNo, now, actor));
            db.Add(FundLedger.Entry(account, FundRules.KindTransferIn, balance, date, Source, separation.Id, item.From.EmployeeNo, now, actor));
            foreach (var (a, direction) in new[] { (old, "out"), (account, "in") })
            {
                db.Add(new OutboxMessage
                {
                    Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = FundEvents.Transferred, AggregateType = FundEvents.AccountAggregate, AggregateId = a.Id,
                    Payload = JsonSerializer.SerializeToDocument(new
                    {
                        accountId = a.Id, companyId = a.CompanyId, schemeCode = a.SchemeCode, direction, amount = balance, currencyCode = a.CurrencyCode.Trim(), entryDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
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
    private static async Task<string?> PayCurrencyAsync(HrmDbContext db, Guid employmentId, DateOnly day, CancellationToken ct) =>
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
                        var item = await FundTransfers.FollowAsync(db, held, id, context.Now, context.Actor, ct).ConfigureAwait(false);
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
