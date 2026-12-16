using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The job <c>hrm.case_anonymous_notices</c> (daily; review S1.72 part b M4, coordinator's ruling R-1309): an anonymous report or a reporter's reply raises no notice
/// when it arrives, so no notice, event or delivery carries the time of day it was sent. Once a day this job tells the case's team, with the neutral case notice,
/// about every anonymous case whose reporter wrote since, and clears the reporter row's pending day.
/// </summary>
internal sealed class CaseAnonymousNoticeJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.case_anonymous_notices";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var told = 0;
        var read = Documents.DocumentJobContext.Chunk;
        while (read == Documents.DocumentJobContext.Chunk)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var due = await db.Set<CaseAnonymousReporter>()
                    .FromSqlInterpolated($"select * from hrm.case_anonymous_reporters where notice_pending_on is not null order by id limit {Documents.DocumentJobContext.Chunk} for update skip locked")
                    .ToListAsync(ct).ConfigureAwait(false);
                read = due.Count;
                foreach (var reporter in due)
                {
                    reporter.NoticePendingOn = null;
                    reporter.RowVersion++;
                    var c = await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == reporter.CaseId, ct).ConfigureAwait(false);
                    if (c is null || c.PurgedAt is not null || !CaseStatuses.Working.Contains(c.Status))
                    {
                        continue;
                    }

                    var members = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
                    CaseEvents.Notify(db, CaseNames.AttentionEvent, c, members, context.Now, context.Actor, includeActor: true);
                    told++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"anonymous cases announced: {told}", cancellationToken).ConfigureAwait(false);
    }
}
