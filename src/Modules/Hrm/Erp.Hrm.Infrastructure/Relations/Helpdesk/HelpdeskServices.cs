using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>Registration of the HR helpdesk and the knowledge base (slice S1.72c).</summary>
public static class HelpdeskServices
{
    /// <summary>Both hosts: the helpdesk and knowledge-base services (the worker needs them for its own readers too).</summary>
    public static IServiceCollection AddHrmHelpdesk(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<CaseCalendar>();
        services.TryAddScoped<IHelpdeskService, HelpdeskService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kernel.Contracts.Documents.IAttachmentOwner, HelpdeskTicketFileOwner>()); // G14: files on a ticket
        services.TryAddScoped<IKnowledgeBaseService, KnowledgeBaseService>();
        services.TryAddScoped<IEngagementService, Engagement.EngagementService>(); // S1.72c instalment 2 (CR-180)
        services.AddSingleton(new Kernel.Contracts.Settings.SettingDelegation(Contracts.Generated.HrmSettingKeys.HrmDirectoryStaffEnabled, EngagementPermissions.DirectoryManage)); // S1.71a
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmHelpdesk"/> and the job <c>hrm.helpdesk_sla</c>.</summary>
    public static IServiceCollection AddHrmHelpdeskWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmHelpdesk();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, HelpdeskSlaJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Engagement.EngagementJob>());
        return services;
    }
}

/// <summary>
/// The job <c>hrm.helpdesk_sla</c> (hourly; slice S1.72c, FR-HRM-ERL-05): a live ticket whose first-answer or resolution deadline has passed is announced once for each deadline to the
/// agents of its queue and its assignee (<c>breach_response_at</c>, <c>breach_resolution_at</c>). Nothing else changes: a ticket is never closed or answered by the clock.
/// </summary>
internal sealed class HelpdeskSlaJob(IClock clock) : IJobHandler
{
    public string Code => HelpdeskNames.SlaJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var announced = 0;
        var read = Documents.DocumentJobContext.Chunk;
        while (read == Documents.DocumentJobContext.Chunk)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var now = context.Now;
                var due = await db.Set<HelpdeskTicket>()
                    .Where(t => (t.Status == HelpdeskCodes.Open || t.Status == HelpdeskCodes.PendingRequester)
                        && ((t.FirstResponseAt == null && t.ResponseDueAt <= now && t.BreachResponseAt == null) || (t.ResolutionDueAt <= now && t.BreachResolutionAt == null)))
                    .OrderBy(t => t.Id).Take(Documents.DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = due.Count;
                foreach (var t in due)
                {
                    if (t.FirstResponseAt == null && t.ResponseDueAt <= now && t.BreachResponseAt == null)
                    {
                        t.BreachResponseAt = now;
                    }

                    if (t.ResolutionDueAt <= now && t.BreachResolutionAt == null)
                    {
                        t.BreachResolutionAt = now;
                    }

                    EmploymentApplier.Bump(t, now, context.Actor);
                    var told = await HelpdeskEvents.AgentsAsync(db, t.QueueId, ct).ConfigureAwait(false);
                    if (t.AssigneeUserId is { } assignee)
                    {
                        told.Add(assignee);
                    }

                    HelpdeskEvents.Notify(db, HelpdeskNames.BreachEvent, t, told, now, context.Actor);
                    announced++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"helpdesk deadlines announced: {announced}", cancellationToken).ConfigureAwait(false);
    }
}
