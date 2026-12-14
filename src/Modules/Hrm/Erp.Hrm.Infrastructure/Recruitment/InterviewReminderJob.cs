using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The job <c>hrm.interview_reminders</c> (slice S1.66b Build item 11; FR-HRM-REC-06): every 15 minutes each panel member of a scheduled interview that starts within the
/// company's setting <c>hrm.rec.interview_reminder_hours</c> (0 means not set) gets one <c>hrm.interview.reminder</c> notice. An interview time is reminded once
/// (<c>reminded_for</c> holds the start time reminded); a reschedule clears it, so the new time is reminded again. The notice names no candidate.
/// </summary>
internal sealed class InterviewReminderJob(IClock clock) : IJobHandler
{
    public string Code => RecruitmentNames.InterviewReminderJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var raised = 0;
        await job.CommitChunkAsync(async (connection, transaction, ct) =>
        {
            var (db, applier) = context.Open(connection);
            await using var _d = db;
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
            var now = context.Now;
            var horizon = now.AddHours(168);
            var candidates = await (from i in db.Set<Interview>().Where(i => i.Status == "scheduled" && i.StartsAt > now && i.StartsAt <= horizon && (i.RemindedFor == null || i.RemindedFor != i.StartsAt))
                                    join a in db.Set<JobApplication>().AsNoTracking() on i.ApplicationId equals a.Id
                                    join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                                    orderby i.StartsAt
                                    select new { Interview = i, a.CompanyId, p.Title }).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
            foreach (var x in candidates)
            {
                var hours = (await context.SettingAsync("hrm.rec.interview_reminder_hours", x.CompanyId, ct).ConfigureAwait(false)) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : 0;
                if (hours <= 0 || x.Interview.StartsAt > now.AddHours(hours))
                {
                    continue;
                }

                var zone = await applier.ZoneAsync(x.CompanyId, ct).ConfigureAwait(false);
                var panelIds = await db.Set<InterviewPanel>().AsNoTracking().Where(p => p.InterviewId == x.Interview.Id && p.Response != "declined").Select(p => p.InterviewerEmploymentId).ToListAsync(ct).ConfigureAwait(false);
                foreach (var member in await db.Set<Employment>().AsNoTracking().Where(e => panelIds.Contains(e.Id)).ToListAsync(ct).ConfigureAwait(false))
                {
                    if (member.UserRef is not { } user)
                    {
                        continue;
                    }

                    applier.RaiseFor(RecruitmentNames.PanelReminderEvent, "hrm.interviews", x.Interview.Id, now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["interview_id"] = x.Interview.Id,
                        ["posting_title"] = x.Title,
                        ["when"] = TimeZoneInfo.ConvertTime(x.Interview.StartsAt, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        ["round"] = x.Interview.Round.ToString(CultureInfo.InvariantCulture),
                        ["recipient_user_id"] = user,
                        ["company_id"] = x.CompanyId,
                        ["link"] = "/me/interviews",
                    });
                    raised++;
                }

                x.Interview.RemindedFor = x.Interview.StartsAt;
                EmploymentApplier.Bump(x.Interview, now, context.Actor);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, null, null, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{raised} interview reminders raised.", cancellationToken).ConfigureAwait(false);
    }
}
