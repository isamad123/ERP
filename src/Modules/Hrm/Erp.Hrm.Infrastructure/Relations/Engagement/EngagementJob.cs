using Erp.BuildingBlocks.Application.Security;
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

        // Every step pages through all rows in id order, one committed chunk per page (review S1.72c-2 M3: nobody past the first page is left out, and nobody is read twice).
        done += await PagesAsync<Announcement>(job, context, (db, last, ct) => db.Set<Announcement>().Where(a => a.Status == "draft" && a.PublishAt != null && a.PublishAt <= context.Now && (a.ExpiresAt == null || a.ExpiresAt > context.Now) && a.Id > last).OrderBy(a => a.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                foreach (var a in rows)
                {
                    await EngagementSync.PublishAsync(db, org, applier, a, context.Now, context.Actor, ct).ConfigureAwait(false);
                }

                return rows.Count;
            }, a => a.Id, cancellationToken).ConfigureAwait(false);

        done += await PagesAsync<Announcement>(job, context, (db, last, ct) => db.Set<Announcement>().Where(a => a.Status == "published" && (a.ExpiresAt == null || a.ExpiresAt > context.Now) && a.Id > last).OrderBy(a => a.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var count = 0;
                foreach (var a in rows)
                {
                    var today = await context.TodayAsync(applier, a.CompanyId, ct).ConfigureAwait(false);
                    await EngagementSync.SyncAudienceAsync(db, org, a, today, context.Now, context.Actor, ct).ConfigureAwait(false);
                    if (!a.RequiresAck)
                    {
                        continue;
                    }

                    var interval = Interval(await context.SettingAsync(HrmSettingKeys.HrmErlAckReminderDays, a.CompanyId, ct).ConfigureAwait(false));
                    var since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(a.PublishedAt ?? context.Now, await applier.ZoneAsync(a.CompanyId, ct).ConfigureAwait(false)).DateTime);
                    var open = await db.Set<AnnouncementAudience>().Where(x => x.AnnouncementId == a.Id && x.RemovedAt == null && x.AcknowledgedAt == null && x.UserId != null).ToListAsync(ct).ConfigureAwait(false);
                    foreach (var x in open.Where(x => EngagementRules.ReminderDue(interval, today, x.LastRemindedOn, since, x.RemindersSent)))
                    {
                        x.RemindersSent++;
                        x.LastRemindedOn = today;
                        EmploymentApplier.Bump(x, context.Now, context.Actor);
                        EngagementSupport.Notify(db, EngagementNames.AnnouncementReminderEvent, EngagementNames.AnnouncementAggregate, a.Id, a.CompanyId, "/announcements/" + a.Id.ToString("D"), x.UserId!.Value, context.Now, context.Actor, a.Critical);
                        count++;
                    }
                }

                return count;
            }, a => a.Id, cancellationToken).ConfigureAwait(false);

        // polls and surveys after their last day close, and their held answers are released in random order
        done += await PagesAsync<Poll>(job, context, (db, last, ct) => db.Set<Poll>().Where(p => p.Status == "open" && p.Id > last).OrderBy(p => p.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var count = 0;
                foreach (var p in rows)
                {
                    if (p.ClosesOn < await context.TodayAsync(applier, p.CompanyId, ct).ConfigureAwait(false))
                    {
                        await EngagementClose.ClosePollAsync(db, p, context.Now, context.Actor, await job.Services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false), await MinGroupAsync(context, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                        count++;
                    }
                }

                return count;
            }, p => p.Id, cancellationToken).ConfigureAwait(false);

        done += await PagesAsync<Survey>(job, context, (db, last, ct) => db.Set<Survey>().Where(s => s.Status == "open" && s.Id > last).OrderBy(s => s.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var count = 0;
                foreach (var s in rows)
                {
                    if (s.ClosesOn < await context.TodayAsync(applier, s.CompanyId, ct).ConfigureAwait(false))
                    {
                        await EngagementClose.CloseSurveyAsync(db, s, context.Now, context.Actor, await job.Services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false), await MinGroupAsync(context, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                        count++;
                    }
                }

                return count;
            }, s => s.Id, cancellationToken).ConfigureAwait(false);

        // anything a close left in the holding tables (a sheet that predates the row lock of R-1570) is released in the same shuffled way, so no hold stays for good
        done += await PagesAsync<Poll>(job, context, (db, last, ct) => db.Set<Poll>().Where(p => p.Status == "closed" && p.Id > last && db.Set<PollHold>().Any(h => h.PollId == p.Id)).OrderBy(p => p.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                foreach (var p in rows)
                {
                    await EngagementClose.ClosePollAsync(db, p, context.Now, context.Actor, await job.Services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false), await MinGroupAsync(context, ct).ConfigureAwait(false), ct, leftovers: true).ConfigureAwait(false);
                }

                return rows.Count;
            }, p => p.Id, cancellationToken).ConfigureAwait(false);

        done += await PagesAsync<Survey>(job, context, (db, last, ct) => db.Set<Survey>().Where(s => s.Status == "closed" && s.Id > last && db.Set<SurveyHold>().Any(h => h.SurveyId == s.Id)).OrderBy(s => s.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                foreach (var s in rows)
                {
                    await EngagementClose.CloseSurveyAsync(db, s, context.Now, context.Actor, await job.Services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false), await MinGroupAsync(context, ct).ConfigureAwait(false), ct, leftovers: true).ConfigureAwait(false);
                }

                return rows.Count;
            }, s => s.Id, cancellationToken).ConfigureAwait(false);

        // what closed before the number was kept with it gets the one that holds now, before anybody changes it (R-3351)
        done += await PagesAsync<Poll>(job, context, (db, last, ct) => db.Set<Poll>().Where(p => p.Status == "closed" && p.MinGroup == null && p.Id > last).OrderBy(p => p.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var now = await MinGroupAsync(context, ct).ConfigureAwait(false);
                foreach (var p in rows)
                {
                    p.MinGroup = now;
                    EmploymentApplier.Bump(p, context.Now, context.Actor);
                }

                return rows.Count;
            }, p => p.Id, cancellationToken).ConfigureAwait(false);

        done += await PagesAsync<Survey>(job, context, (db, last, ct) => db.Set<Survey>().Where(s => s.Status == "closed" && s.MinGroup == null && s.Id > last).OrderBy(s => s.Id).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var now = await MinGroupAsync(context, ct).ConfigureAwait(false);
                foreach (var s in rows)
                {
                    s.MinGroup = now;
                    EmploymentApplier.Bump(s, context.Now, context.Actor);
                }

                return rows.Count;
            }, s => s.Id, cancellationToken).ConfigureAwait(false);

        // survey reminders go to people who have not finished; nothing in a reminder says who finished
        done += await PagesAsync<SurveyInvite>(job, context, (db, last, ct) => (from i in db.Set<SurveyInvite>()
                                                                               join s in db.Set<Survey>() on i.SurveyId equals s.Id
                                                                               where s.Status == "open" && i.CompletedOn == null && i.UserId != null && i.Id > last
                                                                               orderby i.Id
                                                                               select i).Take(Chunk).ToListAsync(ct),
            async (db, applier, org, rows, ct) =>
            {
                var count = 0;
                var ids = rows.Select(r => r.SurveyId).Distinct().ToList();
                var surveys = await db.Set<Survey>().AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct).ConfigureAwait(false);
                foreach (var i in rows)
                {
                    var s = surveys[i.SurveyId];
                    var today = await context.TodayAsync(applier, s.CompanyId, ct).ConfigureAwait(false);
                    var interval = Interval(await context.SettingAsync(HrmSettingKeys.HrmErlSurveyReminderDays, s.CompanyId, ct).ConfigureAwait(false));
                    var since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.OpenedAt ?? context.Now, await applier.ZoneAsync(s.CompanyId, ct).ConfigureAwait(false)).DateTime);
                    if (s.ClosesOn >= today && EngagementRules.ReminderDue(interval, today, i.LastRemindedOn, since, i.RemindersSent))
                    {
                        i.RemindersSent++;
                        i.LastRemindedOn = today;
                        EmploymentApplier.Bump(i, context.Now, context.Actor);
                        EngagementSupport.Notify(db, EngagementNames.SurveyReminderEvent, EngagementNames.SurveyAggregate, s.Id, s.CompanyId, "/surveys/" + s.Id.ToString("D"), i.UserId!.Value, context.Now, context.Actor);
                        count++;
                    }
                }

                return count;
            }, i => i.Id, cancellationToken).ConfigureAwait(false);

        await job.LogAsync("info", $"engagement items handled: {done}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs one step page by page: each page is read after the last id of the previous one and handled in its own committed chunk.</summary>
    private static async Task<int> PagesAsync<T>(
        IJobExecution job,
        DocumentJobContext context,
        Func<Erp.Hrm.Infrastructure.Generated.HrmDbContext, Guid, CancellationToken, Task<List<T>>> read,
        Func<Erp.Hrm.Infrastructure.Generated.HrmDbContext, EmploymentApplier, IOrgStructure, List<T>, CancellationToken, Task<int>> handle,
        Func<T, Guid> idOf,
        CancellationToken cancellationToken)
    {
        var total = 0;
        var last = Guid.Empty;
        var size = Chunk;
        while (size == Chunk)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var rows = await read(db, last, ct).ConfigureAwait(false);
                size = rows.Count;
                if (rows.Count > 0)
                {
                    last = idOf(rows[^1]); // the database orders the page, so its last row is the cursor
                    total += await handle(db, applier, job.Services.GetRequiredService<IOrgStructure>(), rows, ct).ConfigureAwait(false);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    private static async Task<int> MinGroupAsync(DocumentJobContext context, CancellationToken ct) =>
        Interval(await context.SettingAsync(HrmSettingKeys.HrmErlSurveyMinGroup, Guid.Empty, ct).ConfigureAwait(false)); // a setting of the whole customer

    private static int Interval(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
}
