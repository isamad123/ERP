using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.LoanTransfer;

/// <summary>What one pass did: the loans moved, those that stay with the reason, and the moves that failed, each with the employment and the error's code (never a value of a row).</summary>
internal sealed record LoanFollowOutcome(int Moved, int Staying, IReadOnlyList<string> Failed)
{
    public static LoanFollowOutcome None { get; } = new(0, 0, []);

    public LoanFollowOutcome Plus(LoanFollowOutcome other) => new(Moved + other.Moved, Staying + other.Staying, [.. Failed, .. other.Failed]);
}

/// <summary>
/// Follows the loans of one person from company to company (slice S1.75b review M2 and L5, R-2181): moves what is due now, writes on every loan that stays why it stays
/// (<c>hrm.loans.transfer_waiting</c>, the list of the outstanding loans report), tells payroll once when a person has to act, and goes on to the next company when the person moved again.
/// Each step stands on a savepoint: a move that fails leaves that person's loans as they were, with the state <c>failed</c>, and stops nobody else.
/// </summary>
internal static class LoanTransferFollower
{
    private const string Savepoint = "loan_transfer";

    /// <summary>
    /// Makes sure every company these people go to has a series of loan numbers, <b>before the transaction writes anything</b>: a company's first series is made on a connection of its own, which
    /// would wait for the change log's lock that the first write of this transaction takes, and never get it. A company that cannot have one is left to the move, which then says so.
    /// </summary>
    public static async Task PrepareAsync(HrmDbContext db, IServiceProvider services, IReadOnlyCollection<Guid> employmentIds, DateTimeOffset now, CancellationToken ct)
    {
        var companies = new HashSet<Guid>();
        var seen = employmentIds.ToHashSet();
        var step = employmentIds.ToList();
        while (step.Count > 0)
        {
            var next = await db.Set<Employment>().AsNoTracking().Where(e => e.PreviousEmploymentId != null && step.Contains(e.PreviousEmploymentId.Value)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
            companies.UnionWith(next.Select(n => n.CompanyId));
            step = [.. next.Select(n => n.Id).Where(seen.Add)];
        }

        var numbers = services.GetRequiredService<INumberAllocator>();
        foreach (var company in companies.Order())
        {
            try
            {
                await numbers.CheckManualAsync(new NumberRequest(LoanService.NumberType, company, null, DateOnly.FromDateTime(now.UtcDateTime)), "0", ct).ConfigureAwait(false); // makes the default series when there is none; takes no number
            }
            catch (NumberingException)
            {
                // The move to this company fails with the reason and is recorded as failed.
            }
        }
    }

    public static async Task<LoanFollowOutcome> FollowAsync(HrmDbContext db, IServiceProvider services, Guid employmentId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var outcome = LoanFollowOutcome.None;
        var seen = new HashSet<Guid>();
        Guid? step = employmentId;
        while (step is { } id && seen.Add(id) && await LoanTransfers.FindAsync(db, id, ct).ConfigureAwait(false) is var (from, to, _) && from.Id == id)
        {
            outcome = outcome.Plus(await StepAsync(db, services, id, now, actor, ct).ConfigureAwait(false));
            step = to.Status == "separated" ? to.Id : null;
        }

        return outcome;
    }

    private static async Task<LoanFollowOutcome> StepAsync(HrmDbContext db, IServiceProvider services, Guid employmentId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction ?? throw new InvalidOperationException("The loans of a transfer are followed inside a transaction.");
        await tx.CreateSavepointAsync(Savepoint, ct).ConfigureAwait(false);
        try
        {
            var moved = await LoanTransfers.MoveDueAsync(db, services, employmentId, null, now, actor, ct).ConfigureAwait(false);
            var staying = await RecordAsync(db, services, employmentId, failed: false, tell: true, now, actor, ct).ConfigureAwait(false);
            await tx.ReleaseSavepointAsync(Savepoint, ct).ConfigureAwait(false);
            return new LoanFollowOutcome(moved, staying, []);
        }
        catch (Exception e) when (e is not OperationCanceledException && tx.GetDbTransaction().Connection is not null)
        {
            await tx.RollbackToSavepointAsync(Savepoint, ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return new LoanFollowOutcome(0, await RecordAsync(db, services, employmentId, failed: true, tell: true, now, actor, ct).ConfigureAwait(false), [$"{employmentId}: {Code(e)}"]);
        }
    }

    /// <summary>The kind of the error with the database's code and constraint: enough to find the cause, and nothing of the row.</summary>
    private static string Code(Exception e) =>
        (e as PostgresException ?? e.InnerException as PostgresException) is { } p ? $"{p.SqlState} {p.ConstraintName}".TrimEnd() : e.GetType().Name;

    /// <summary>Writes on each loan that stays with the first company why it stays; a loan that came to a state a person has to act on is told to payroll, once. Returns how many stay.</summary>
    public static async Task<int> RecordAsync(HrmDbContext db, IServiceProvider services, Guid employmentId, bool failed, bool tell, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        if (await LoanTransfers.FindAsync(db, employmentId, ct).ConfigureAwait(false) is not var (from, to, separation))
        {
            return 0;
        }

        var items = (await LoanTransfers.PlanAsync(db, services, from, to, separation, null, ct).ConfigureAwait(false)).Where(i => i.Loan.Status is "active" or "approved").ToList();
        var states = items.ToDictionary(i => i.Loan.Id, i => failed && i.State == LoanTransferStates.Due ? LoanTransferStates.Failed : i.State);
        var changed = items.Where(i => i.Loan.TransferWaiting != states[i.Loan.Id]).Select(i => i.Loan.Id).ToList();
        if (changed.Count > 0)
        {
            foreach (var loan in await db.Set<Loan>().Where(l => changed.Contains(l.Id)).ToListAsync(ct).ConfigureAwait(false))
            {
                loan.TransferWaiting = states[loan.Id];
                EmploymentApplier.Bump(loan, now, actor);
            }

            var news = items.Where(i => changed.Contains(i.Loan.Id) && LoanTransferRules.NeedsPerson(states[i.Loan.Id])).ToList();
            if (tell && news.Count > 0)
            {
                db.Add(new OutboxMessage
                {
                    Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = LoanEvents.TransferWaiting, AggregateType = LoanEvents.AggregateType, AggregateId = news[0].Loan.Id,
                    // The number of loans and no amount and no name (GHR-06): the list shows the rest to those who may read it.
                    Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
                    {
                        ["employment_id"] = from.Id, ["employee_no"] = from.EmployeeNo, ["company_id"] = from.CompanyId, ["loans"] = news.Count.ToString(CultureInfo.InvariantCulture),
                        ["link"] = "/payroll/loan-reports",
                    }),
                    Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return items.Count;
    }
}

/// <summary>
/// The daily job <c>hrm.loan_transfer_daily</c> (R-2181): everybody who moved to another company of the group and still has a loan with the earlier one. It moves what became possible without
/// an event (a loan type was made, a calendar was extended, a request was decided, a period closed without a run) and keeps the reason of the rest. Running it again changes nothing.
/// </summary>
internal sealed class LoanTransferJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.loan_transfer_daily";
    private const int Chunk = 25; // each person's loans stay held until the chunk is saved

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        Guid? after = null;
        var total = LoanFollowOutcome.None;
        while (true)
        {
            var (start, read) = (after, 0);
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var owned = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = LoanTransfers.Movers(db);
                if (start is { } cursor)
                {
                    query = query.Where(e => e.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(e => e.Id).Take(Chunk).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                await LoanTransferFollower.PrepareAsync(db, job.Services, page, context.Now, ct).ConfigureAwait(false);
                foreach (var id in page)
                {
                    after = id;
                    total = total.Plus(await LoanTransferFollower.FollowAsync(db, job.Services, id, context.Now, context.Actor, ct).ConfigureAwait(false));
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < Chunk)
            {
                break;
            }
        }

        foreach (var failure in total.Failed.Take(100))
        {
            await job.LogAsync("warning", $"the loans of employment {failure} did not move; tried again tomorrow", cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"loans moved {total.Moved}, staying {total.Staying}, moves that failed {total.Failed.Count}", cancellationToken).ConfigureAwait(false);
    }
}
