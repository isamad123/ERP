using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Contracts.Publications;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>
/// The daily job <c>hrm.policy_audience_daily</c> (slice S1.24c, ruling Q7; FR-HRM-DOC-06): for every published publication the audience is worked out again (a new joiner is added and told, a
/// person who no longer meets the rule is marked removed), then a person who has not accepted is reminded at the days of the company setting <c>hrm.policies.reminder_days</c> after joining the audience.
/// A withdrawn or superseded publication is left alone. One transaction per publication.
/// </summary>
internal sealed class PublicationDailyJob(IClock clock) : IJobHandler
{
    public string Code => PublicationEvents.DailyJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var org = job.Services.GetRequiredService<IOrgStructure>();
        List<Guid> ids;
        {
            var (db, _) = context.OpenReader();
            await using var _ = db;
            ids = await db.Set<PolicyPublication>().AsNoTracking().Where(p => p.Status == PublicationStatuses.Published).OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        int joined = 0, reminded = 0;
        foreach (var id in ids)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var row = await db.Set<PolicyPublication>().FirstOrDefaultAsync(p => p.Id == id && p.Status == PublicationStatuses.Published, ct).ConfigureAwait(false);
                if (row is null)
                {
                    return;
                }

                var today = await context.TodayAsync(applier, row.CompanyId, ct).ConfigureAwait(false);
                var change = await PublicationAudience.RefreshAsync(db, org, row, today, context.Now, context.Actor, ct).ConfigureAwait(false);
                if (change.Added.Count > 0)
                {
                    await PublicationEventRaiser.RaiseAsync(db, applier, PublicationEvents.Published, row, [.. change.Added.Select(a => a.EmploymentId)], context.Now, context.Actor, ct).ConfigureAwait(false);
                    joined += change.Added.Count;
                }

                if (row.RequiresAck)
                {
                    var days = PublicationRules.NormalizeDays(await context.IntListSettingAsync(PublicationEvents.ReminderSetting, row.CompanyId, ct).ConfigureAwait(false));
                    var acked = await db.Set<PolicyAcknowledgement>().AsNoTracking().Where(a => a.PublicationId == id).Select(a => a.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
                    var open = await db.Set<PolicyAudience>().Where(a => a.PublicationId == id && a.RemovedAt == null && !acked.Contains(a.EmploymentId)).ToListAsync(ct).ConfigureAwait(false);
                    var due = open.Where(a => PublicationRules.ReminderDue(a.AddedOn, today, a.RemindersSent, days)).ToList();
                    foreach (var a in due)
                    {
                        a.RemindersSent++;
                        a.LastRemindedOn = today;
                        a.UpdatedAt = context.Now;
                        a.UpdatedBy = context.Actor;
                        a.RowVersion++;
                    }

                    if (due.Count > 0)
                    {
                        await PublicationEventRaiser.RaiseAsync(db, applier, PublicationEvents.Reminder, row, [.. due.Select(a => a.EmploymentId)], context.Now, context.Actor, ct).ConfigureAwait(false);
                        reminded += due.Count;
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"{ids.Count} publications checked, {joined} people joined an audience, {reminded} reminders raised.", cancellationToken).ConfigureAwait(false);
    }
}
