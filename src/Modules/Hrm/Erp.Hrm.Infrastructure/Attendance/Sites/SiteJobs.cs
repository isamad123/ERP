using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// The end of document type <c>hrm.temporary_site</c> (slice S1.64a Build item 2; FR-HRM-ATT-29, FR-XM-32): approved, the site is active from the later of the day asked for
/// and the company's today, until it expires; refused, it is archived with the approver's comment; returned or withdrawn, it is a draft again. A site that expired while it
/// waited is archived whatever the decision (it would validate nothing). The person who asked is a subject of the request and never decides it.
/// </summary>
internal sealed class TemporarySiteHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public const string NotPending = "errors.hrm.site.not_pending";

    public string DocumentType => SiteNames.TemporarySiteDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.attendance_sites where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var row = await db.Set<AttendanceSite>().FirstOrDefaultAsync(s => s.Id == outcome.DocumentId && s.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == SiteStatuses.Pending, row.Status == SiteStatuses.Draft && row.WorkflowInstanceId == outcome.InstanceId, NotPending))
        {
            return;
        }

        var now = clock.UtcNow;
        var expired = row.ExpiresAt is { } expires && expires <= now;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved when !expired:
                var applier = services.GetRequiredService<EmploymentApplier>();
                var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
                var first = row.EffectiveFrom is { } asked && asked > today ? asked : today;

                // The approval covers the boundary asked for (review S1.64 M2): boundaries cannot change while the request waits, and one must be in force on the first day.
                if (!await db.Set<GeoFence>().AnyAsync(f => f.SiteId == row.Id && f.WithdrawnAt == null && f.ValidFrom <= first && (f.ValidTo == null || f.ValidTo > first), cancellationToken).ConfigureAwait(false))
                {
                    throw new WorkflowException(SiteRules.NoFence);
                }

                row.Status = SiteStatuses.Active;
                row.EffectiveFrom = first;
                break;
            case WorkflowOutcomes.Approved:
            case WorkflowOutcomes.Rejected:
                row.Status = SiteStatuses.Archived;
                row.EndReason = expired ? "expired" : outcome.Comment;
                row.EffectiveFrom = null;
                break;
            case WorkflowOutcomes.Returned:
                row.Status = SiteStatuses.Draft;
                row.EffectiveFrom = null;
                break;
            default:
                row.Status = SiteStatuses.Draft;
                row.EffectiveFrom = null;
                row.WorkflowInstanceId = null;
                break;
        }

        EmploymentApplier.Bump(row, now, outcome.DecidedBy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The job <c>hrm.site_expiry</c> (every 15 minutes; FR-HRM-ATT-29): an active temporary site whose expiry has passed becomes inactive from the company day after the one holding
/// its expiry (or the day after its first day), and a draft or a pending one is archived. The site already validates nothing from its expiry instant, whether or not the job has run (the capture
/// reads <c>expires_at</c>); the job keeps the lists and the lifecycle in step. A pending site's request stays with its approvers, whose decision then archives it.
/// </summary>
internal sealed class SiteExpiryJob(IClock clock) : IJobHandler
{
    public string Code => SiteNames.ExpiryJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var (expired, archived) = (0, 0);
        var read = DocumentJobContext.Chunk;
        while (read == DocumentJobContext.Chunk)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var due = await db.Set<AttendanceSite>()
                    .Where(s => s.Temporary && s.ExpiresAt <= context.Now && (s.Status == SiteStatuses.Active || s.Status == SiteStatuses.Draft))
                    .OrderBy(s => s.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = due.Count;
                foreach (var site in due)
                {
                    if (site.Status == SiteStatuses.Draft)
                    {
                        site.Status = SiteStatuses.Archived;
                        site.EndReason = "expired";
                        archived++;
                    }
                    else
                    {
                        // The day holding the expiry stays in force up to the expiry instant (InForce compares the instant), so the site ends on the day after it
                        // (review S1.64 M3): the job never takes away hours a late offline punch may have been captured in.
                        var expiryDay = await applier.TodayAsync(site.CompanyId, site.ExpiresAt!.Value, ct).ConfigureAwait(false);
                        site.Status = SiteStatuses.Inactive;
                        site.EffectiveTo = site.EffectiveFrom is { } from && from > expiryDay ? from.AddDays(1) : expiryDay.AddDays(1);
                        site.EndReason = "expired";
                        expired++;
                    }

                    EmploymentApplier.Bump(site, context.Now, context.Actor);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"temporary sites expired: {expired}, drafts archived: {archived}", cancellationToken).ConfigureAwait(false);
    }
}
