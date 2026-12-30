using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance;

/// <summary>
/// The daily job <c>hrm.review_phase_reminders</c> (slice S1.49a Build item 1; FR-HRM-PRF-01): when a phase deadline of an open cycle has come (the company's date), each person who
/// still has something to do in that phase gets one <c>hrm.review.phase_due</c> event: the employee for goal setting (until a goal of theirs is approved) and self review, the line
/// manager for manager review, calibration input and sign-off. A phase is reminded once (the cycle keeps the time in <c>phase_reminders</c>); moving a deadline reminds again. A closed
/// cycle is never reminded. The change log names the job actor.
/// Gap part G34 (B156, R-3867, R-3868): the same run tells each reviewer once per round that reviews wait for them, and reminds them of the unsent ones the days before the deadline that HR set
/// (<c>hrm.prf.reminder_days</c>). Feedback about a colleague (peer, 360) goes out as a private notice, and no number of these notices stands in the job's log: neither may tell who was asked or who answered.
/// </summary>
internal sealed class PhaseReminderJob(IClock clock) : IJobHandler
{
    /// <summary>Nobody is reminded of the review of somebody who has left (R-3885).</summary>
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    public string Code => PerformanceEvents.PhaseJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        List<Guid> cycleIds = [];
        await job.CommitChunkAsync(async (connection, transaction, ct) =>
        {
            var (db, _) = context.Open(connection);
            await using var _d = db;
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
            cycleIds = await db.Set<ReviewCycle>().AsNoTracking().Where(c => c.Status != PerformanceStatus.Draft && c.Status != PerformanceStatus.Closed).OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        }, null, null, cancellationToken).ConfigureAwait(false);

        var raised = 0;
        foreach (var cycleId in cycleIds)
        {
            var count = 0;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                count = 0;
                var (db, applier) = context.Open(connection);
                await using var _d = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(cycleId)}, 0))", ct).ConfigureAwait(false);
                var cycle = await db.Set<ReviewCycle>().FirstOrDefaultAsync(c => c.Id == cycleId, ct).ConfigureAwait(false);
                if (cycle is null || !PerformanceRules.IsOpen(cycle.Status))
                {
                    return;
                }

                var today = await context.TodayAsync(applier, cycle.CompanyId, ct).ConfigureAwait(false);
                var (phases, _) = PerformanceRules.ParsePhases(cycle.Phases.RootElement, DateOnly.MinValue);
                if (phases is null)
                {
                    return;
                }

                var reminded = cycle.PhaseReminders is { } r && r.RootElement.ValueKind == JsonValueKind.Object ? r.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : [];
                var due = PerformanceRules.PhasesDue(cycle.Status, phases, today, reminded);
                if (due.Count == 0)
                {
                    return;
                }

                var participants = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId && p.Status != PerformanceStatus.Excluded).ToListAsync(ct).ConfigureAwait(false);
                var employmentIds = participants.Select(p => p.EmploymentId).Concat(participants.Where(p => p.ManagerEmploymentId != null).Select(p => p.ManagerEmploymentId!.Value)).Distinct().ToList();
                var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
                var now = clock.UtcNow;
                var marks = cycle.PhaseReminders is { } existing ? JsonNode.Parse(existing.RootElement.GetRawText())!.AsObject() : [];
                foreach (var phase in due)
                {
                    foreach (var p in participants)
                    {
                        if (phase == "goal_setting" && p.Status != PerformanceStatus.NotStarted)
                        {
                            continue; // already has an approved goal
                        }

                        if (p.Status == "signed_off")
                        {
                            continue;
                        }

                        var subject = employments.GetValueOrDefault(p.EmploymentId);
                        var recipient = PerformanceRules.ForEmployee(phase) ? subject : p.ManagerEmploymentId is { } m ? employments.GetValueOrDefault(m) : null;
                        if (subject is null || !CurrentStatuses.Contains(subject.Status) || recipient?.UserRef is not { } user)
                        {
                            continue;
                        }

                        applier.RaiseFor(PerformanceEvents.PhaseDue, PerformanceEvents.CycleAggregateType, cycle.Id, now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["cycle_id"] = cycle.Id,
                            ["cycle_name"] = cycle.Name,
                            ["phase"] = phase,
                            ["deadline"] = phases[phase].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["employment_id"] = subject.Id,
                            ["employee_no"] = subject.EmployeeNo,
                            ["recipient_user_id"] = user,
                            ["company_id"] = cycle.CompanyId,
                            ["link"] = phase == "goal_setting" ? "/performance/goals" : "/performance/reviews", // the review phases point to the review screens (S1.49b)
                        });
                        count++;
                    }

                    marks[phase] = now.ToString("O", CultureInfo.InvariantCulture);
                }

                cycle.PhaseReminders = JsonDocument.Parse(marks.ToJsonString());
                EmploymentApplier.Bump(cycle, now, context.Actor);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            raised += count;
            await job.CommitChunkAsync((connection, transaction, ct) => ReviewsAsync(context, connection, transaction, cycleId, ct), null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"{raised} review phase reminders raised for {cycleIds.Count} open cycles.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The notices of the reviews of one round that can be answered now: those not told of yet, then those whose reminder has come. One notice per person for the named kinds and one for feedback.</summary>
    private static async Task ReviewsAsync(DocumentJobContext context, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, Guid cycleId, CancellationToken ct)
    {
        var (db, applier) = context.Open(connection);
        await using var _d = db;
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(cycleId)}, 0))", ct).ConfigureAwait(false);
        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, ct).ConfigureAwait(false);
        if (cycle is null || cycle.Status is not (PerformanceStatus.InProgress or PerformanceStatus.Reviewing))
        {
            return; // before that no review can be answered
        }

        var open = await (from a in db.Set<ReviewAssignment>()
                          join p in db.Set<ReviewParticipant>() on a.ParticipantId equals p.Id
                          join e in db.Set<Employment>() on a.ReviewerEmploymentId equals e.Id
                          where p.CycleId == cycleId && a.Status == "pending" && p.Status != PerformanceStatus.Excluded && p.SignedOffAt == null && e.UserRef != null && CurrentStatuses.Contains(e.Status)
                              && db.Set<Employment>().Any(s => s.Id == p.EmploymentId && CurrentStatuses.Contains(s.Status))
                          orderby a.Id
                          select new { Review = a, User = e.UserRef!.Value }).ToListAsync(ct).ConfigureAwait(false);
        var today = await context.TodayAsync(applier, cycle.CompanyId, ct).ConfigureAwait(false);
        var leads = ReviewRules.Leads(await context.ListSettingAsync(HrmSettingKeys.HrmPrfReminderDays, cycle.CompanyId, ct).ConfigureAwait(false));
        foreach (var person in open.GroupBy(x => (x.User, Private: ReviewRules.IsAnonymous(x.Review.ReviewType))))
        {
            var fresh = person.Where(x => x.Review.AnnouncedAt is null).Select(x => x.Review).ToList();
            var near = person.Where(x => x.Review.AnnouncedAt is not null && ReviewRules.IsNewReminder(ReviewRules.ReminderOn(x.Review.DueDate, today, leads), x.Review.ReminderStage, leads)).Select(x => x.Review).ToList();
            if (fresh.Count > 0)
            {
                Tell(person.Key.Private ? PerformanceEvents.FeedbackWaiting : PerformanceEvents.ReviewWaiting, null);
            }

            if (near.Count > 0)
            {
                Tell(person.Key.Private ? PerformanceEvents.FeedbackReminder : PerformanceEvents.ReviewReminder, near.Min(r => r.DueDate));
            }

            foreach (var told in fresh.Concat(near).GroupBy(r => ReviewRules.ReminderOn(r.DueDate, today, leads))) // somebody told today is not reminded today
            {
                if (person.Key.Private)
                {
                    // The job's own note about a private notice is as private as the notice: no entry in the change log.
                    var ids = told.Select(r => r.Id).ToList();
                    await db.Set<ReviewAssignment>().Where(r => ids.Contains(r.Id)).ExecuteUpdateAsync(u => u.SetProperty(r => r.AnnouncedAt, r => r.AnnouncedAt ?? context.Now).SetProperty(r => r.ReminderStage, told.Key), ct).ConfigureAwait(false);
                    continue;
                }

                foreach (var review in told)
                {
                    review.AnnouncedAt ??= context.Now;
                    review.ReminderStage = told.Key;
                    EmploymentApplier.Bump(review, context.Now, context.Actor);
                }
            }

            void Tell(string type, DateOnly? deadline) => applier.RaiseFor(type, PerformanceEvents.CycleAggregateType, cycle.Id, context.Now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cycle_name"] = cycle.Name, ["deadline"] = deadline?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["recipient_user_id"] = person.Key.User, ["company_id"] = cycle.CompanyId, ["link"] = "/performance/reviews",
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
