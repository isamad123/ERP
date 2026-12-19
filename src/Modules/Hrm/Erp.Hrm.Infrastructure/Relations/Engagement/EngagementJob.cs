using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

/// <summary>
/// The job <c>hrm.engagement_sync</c> (hourly; slice S1.72c instalment 2, FR-HRM-ERL-06, -07, NTF-13): publishes scheduled announcements, adds new joiners to the audience of a live one,
/// reminds people who have not acknowledged one that needs it (at the interval of <c>hrm.erl.ack_reminder_days</c>, not set means none), closes polls and surveys after their last
/// day, and reminds people who have not finished a survey. A survey reminder says only that a survey is waiting: it never tells who answered what (R-1550, R-1553).
/// </summary>
internal sealed class EngagementJob(IClock clock) : IJobHandler
{
    private const int Chunk = DocumentJobContext.Chunk;

    public string Code => EngagementNames.DailyJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var done = 0;
        await job.CommitChunkAsync(async (connection, transaction, ct) =>
        {
            var (db, applier) = context.Open(connection);
            await using var __ = db;
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
            var org = job.Services.GetRequiredService<IOrgStructure>();
            var now = context.Now;
            var actor = context.Actor;

            // 1. scheduled announcements that are due go out
            var due = await db.Set<Announcement>().Where(a => a.Status == "draft" && a.PublishAt != null && a.PublishAt <= now && (a.ExpiresAt == null || a.ExpiresAt > now)).OrderBy(a => a.Id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false);
            foreach (var a in due)
            {
                await EngagementSync.PublishAsync(db, org, applier, a, now, actor, ct).ConfigureAwait(false);
                done++;
            }

            // 2. live announcements: new joiners, people who left the audience, and reminders
            var live = await db.Set<Announcement>().Where(a => a.Status == "published" && (a.ExpiresAt == null || a.ExpiresAt > now)).OrderBy(a => a.Id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false);
            foreach (var a in live)
            {
                var today = await context.TodayAsync(applier, a.CompanyId, ct).ConfigureAwait(false);
                await EngagementSync.SyncAudienceAsync(db, org, a, today, now, actor, ct).ConfigureAwait(false);
                if (!a.RequiresAck)
                {
                    continue;
                }

                var interval = Interval(await context.SettingAsync(HrmSettingKeys.HrmErlAckReminderDays, a.CompanyId, ct).ConfigureAwait(false));
                var since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(a.PublishedAt ?? now, await applier.ZoneAsync(a.CompanyId, ct).ConfigureAwait(false)).DateTime);
                var open = await db.Set<AnnouncementAudience>().Where(x => x.AnnouncementId == a.Id && x.RemovedAt == null && x.AcknowledgedAt == null && x.UserId != null).ToListAsync(ct).ConfigureAwait(false);
                foreach (var x in open.Where(x => EngagementRules.ReminderDue(interval, today, x.LastRemindedOn, since, x.RemindersSent)))
                {
                    x.RemindersSent++;
                    x.LastRemindedOn = today;
                    EmploymentApplier.Bump(x, now, actor);
                    EngagementSupport.Notify(db, EngagementNames.AnnouncementReminderEvent, EngagementNames.AnnouncementAggregate, a.Id, a.CompanyId, "/announcements/" + a.Id.ToString("D"), x.UserId!.Value, now, actor, a.Critical);
                    done++;
                }
            }

            // 3. polls and surveys after their last day close
            foreach (var p in await db.Set<Poll>().Where(p => p.Status == "open").OrderBy(p => p.Id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false))
            {
                if (p.ClosesOn < await context.TodayAsync(applier, p.CompanyId, ct).ConfigureAwait(false))
                {
                    p.Status = "closed";
                    EmploymentApplier.Bump(p, now, actor);
                    done++;
                }
            }

            foreach (var s in await db.Set<Survey>().Where(s => s.Status == "open").OrderBy(s => s.Id).Take(Chunk).ToListAsync(ct).ConfigureAwait(false))
            {
                var today = await context.TodayAsync(applier, s.CompanyId, ct).ConfigureAwait(false);
                if (s.ClosesOn < today)
                {
                    s.Status = "closed";
                    EmploymentApplier.Bump(s, now, actor);
                    done++;
                    continue;
                }

                // 4. a survey reminder goes to people who have not finished; nothing in it says who finished
                var interval = Interval(await context.SettingAsync(HrmSettingKeys.HrmErlSurveyReminderDays, s.CompanyId, ct).ConfigureAwait(false));
                var since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.OpenedAt ?? now, await applier.ZoneAsync(s.CompanyId, ct).ConfigureAwait(false)).DateTime);
                foreach (var i in await db.Set<SurveyInvite>().Where(i => i.SurveyId == s.Id && i.CompletedOn == null && i.UserId != null).Take(Chunk).ToListAsync(ct).ConfigureAwait(false))
                {
                    if (EngagementRules.ReminderDue(interval, today, i.LastRemindedOn, since, i.RemindersSent))
                    {
                        i.RemindersSent++;
                        i.LastRemindedOn = today;
                        EmploymentApplier.Bump(i, now, actor);
                        EngagementSupport.Notify(db, EngagementNames.SurveyReminderEvent, EngagementNames.SurveyAggregate, s.Id, s.CompanyId, "/surveys/" + s.Id.ToString("D"), i.UserId!.Value, now, actor);
                        done++;
                    }
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, null, null, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"engagement items handled: {done}", cancellationToken).ConfigureAwait(false);
    }

    private static int Interval(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
}
