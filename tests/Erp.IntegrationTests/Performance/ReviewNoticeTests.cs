#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.Hrm.Contracts.Performance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Performance;

/// <summary>
/// The notices of a review round (gap part G34, line B156; FR-HRM-PRF-01, FR-HRM-PRF-04; R-3867, R-3868) through the real API, the real daily job, the real event dispatcher and a real PostgreSQL: who takes part
/// and their managers are told once that a round opened, reviewers that a review waits and, before the deadline, that it is not sent; a request for feedback about a colleague is told to that colleague's rater
/// alone, and no list, log, rule or event tells anybody else who was asked. Company dates come from the harness clock in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReviewNoticeTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = ReviewRig.P;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Who was told, sorted; a person told twice stands there twice.</summary>
    private async Task<List<Guid>> ToldAsync(string type, Guid cycle) =>
        [.. (await _h.ScalarAsync<string[]>("select coalesce(array_agg(payload->>'recipient_user_id'), '{}') from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, cycle)).Select(Guid.Parse).Order()];

    private static List<Guid> Sorted(params Guid[] users) => [.. users.Order()];

    private static async Task<Guid> RunAsync(JobRig rig)
    {
        var run = await rig.QueueAsync(PerformanceEvents.PhaseJob, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal("succeeded", await rig.StatusAsync(run, Ct));
        return run;
    }

    private async Task SettingAsync(ReviewRig rig, string[] days)
    {
        var set = await _h.PutAsync(rig.Admin, "/api/cfg/settings/hrm.prf.reminder_days", new { layer = "company", scopeId = rig.Company, value = days, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    [Fact]
    public async Task G34_FR_HRM_PRF_01_opening_a_round_tells_everybody_who_takes_part_and_their_managers_once_and_somebody_added_later_too()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        // Boss, manager and subject take part; the boss and the manager also lead somebody, and are told once.
        Assert.Equal(Sorted(rig.Boss.User, rig.Manager.User, rig.Subject.User), await ToldAsync(PerformanceEvents.RoundOpened, rig.Cycle));
        Assert.Equal("/performance/goals", await _h.ScalarAsync<string>("select payload->>'link' from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 limit 1", Ct, PerformanceEvents.RoundOpened, rig.Cycle));

        var added = await _h.PostAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/participants", new { employmentId = rig.Peers[0].Employment, reason = "Joined the team" }, Ct);
        Assert.True(added.Status is HttpStatusCode.Created or HttpStatusCode.OK, added.Body);
        Assert.Equal(Sorted(rig.Boss.User, rig.Manager.User, rig.Subject.User, rig.Peers[0].User), await ToldAsync(PerformanceEvents.RoundOpened, rig.Cycle));
    }

    /// <summary>R-3885: once the day for the goals has passed, whoever joins the round reads no date.</summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_01_somebody_added_after_the_goals_were_due_is_told_without_a_day_that_has_passed()
    {
        var rig = await ReviewRig.CreateAsync(_h, 2, 0);
        var due = Iso(rig.Today.AddDays(20));
        foreach (var (peer, days) in new[] { (rig.Peers[0], 20), (rig.Peers[1], 1) }) // on the last day, and the day after
        {
            _h.Clock.Advance(TimeSpan.FromDays(days));
            var added = await _h.PostAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/participants", new { employmentId = peer.Employment, reason = "Joined the team" }, Ct);
            Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        }

        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DeliverAsync(jobs, rig.Cycle);
        var (onTime, late) = (await ItemAsync(rig.Peers[0].User), await ItemAsync(rig.Peers[1].User));
        Assert.StartsWith("hrm.review.opened|", onTime, StringComparison.Ordinal);
        Assert.Contains("Goals are due by", onTime, StringComparison.Ordinal);
        Assert.StartsWith("hrm.review.opened_late|", late, StringComparison.Ordinal);
        Assert.DoesNotContain("due", late, StringComparison.Ordinal);
        Assert.DoesNotContain(due, late, StringComparison.Ordinal);
    }

    private Task<string> ItemAsync(Guid user) =>
        _h.ScalarAsync<string>("select string_agg(event_code || '|' || title || '|' || body, ' ') from ntf.in_app_items where user_id = $1 and event_code like 'hrm.review.opened%'", Ct, user);

    /// <summary>Hands every event of the round to its consumers.</summary>
    private async Task DeliverAsync(JobRig jobs, Guid cycle)
    {
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>(); // the rig disposes the provider
        for (var i = 0; i < 20 && await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where aggregate_id = $1 and published_at is null", Ct, cycle) > 0; i++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    /// <summary>R-3886, R-3885: nobody is told of a review before the round can be answered, nor of the review of somebody who has left.</summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_01_reviewers_are_told_when_the_round_can_be_answered_and_only_about_people_who_work_here()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0, ["self", "manager"]);
        await SettingAsync(rig, ["7"]);
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await _h.ExecAsync("update hrm.review_cycles set status = 'goal_setting' where id = $1", Ct, rig.Cycle);
        await RunAsync(jobs);
        Assert.Empty(await ToldAsync(PerformanceEvents.ReviewWaiting, rig.Cycle));

        // The subject has left: the manager still has the own review, and the boss the manager's.
        await _h.ExecAsync("update hrm.review_cycles set status = 'in_progress' where id = $1", Ct, rig.Cycle);
        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, rig.Subject.Employment);
        await RunAsync(jobs);
        Assert.Equal(Sorted(rig.Boss.User, rig.Manager.User), await ToldAsync(PerformanceEvents.ReviewWaiting, rig.Cycle));
        var about = await rig.AssignmentAsync(await rig.ParticipantOfAsync(rig.Subject), "manager", rig.Manager);
        Assert.True(await _h.ScalarAsync<bool>("select announced_at is null from hrm.review_assignments where id = $1", Ct, about));

        // The day the manager reviews are due: the boss is reminded about the manager, nobody about the subject.
        _h.Clock.Advance(TimeSpan.FromDays(320));
        await RunAsync(jobs);
        var phase = await _h.ScalarAsync<string[]>("select array_agg(payload->>'employment_id') from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, PerformanceEvents.PhaseDue, rig.Cycle);
        Assert.Contains(rig.Manager.Employment.ToString(), phase);
        Assert.DoesNotContain(rig.Subject.Employment.ToString(), phase);
    }

    [Fact]
    public async Task G34_FR_HRM_PRF_01_reviewers_are_told_once_that_reviews_wait_and_reminded_only_of_what_they_have_not_sent()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0, ["self", "manager"]);
        await SettingAsync(rig, ["7", "2"]);
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunAsync(jobs);
        await RunAsync(jobs);
        // One each, whatever they have to fill in: the boss a self review and the manager's, the manager theirs and the subject's.
        Assert.Equal(Sorted(rig.Boss.User, rig.Manager.User, rig.Subject.User), await ToldAsync(PerformanceEvents.ReviewWaiting, rig.Cycle));
        Assert.Empty(await ToldAsync(PerformanceEvents.ReviewReminder, rig.Cycle));

        // The subject sends the self review; seven days before the self reviews are due only the other two are reminded, once.
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Subject, await rig.AssignmentAsync(await rig.ParticipantOfAsync(rig.Subject), "self", rig.Subject), new { self_notes = "Done" })).Status);
        _h.Clock.Advance(TimeSpan.FromDays(293));
        await RunAsync(jobs);
        await RunAsync(jobs);
        Assert.Equal(Sorted(rig.Boss.User, rig.Manager.User), await ToldAsync(PerformanceEvents.ReviewReminder, rig.Cycle));
        Assert.Equal(Iso(rig.Today.AddDays(7)), await _h.ScalarAsync<string>("select payload->>'deadline' from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 limit 1", Ct, PerformanceEvents.ReviewReminder, rig.Cycle));
        Assert.Equal(3, (await ToldAsync(PerformanceEvents.ReviewWaiting, rig.Cycle)).Count);

        // Two days before, once more.
        _h.Clock.Advance(TimeSpan.FromDays(5));
        await RunAsync(jobs);
        Assert.Equal(Sorted(rig.Boss.User, rig.Boss.User, rig.Manager.User, rig.Manager.User), await ToldAsync(PerformanceEvents.ReviewReminder, rig.Cycle));
    }

    [Fact]
    public async Task G34_FR_HRM_PRF_01_a_moved_deadline_moves_the_reviews_that_followed_it_and_their_reminder()
    {
        var rig = await ReviewRig.CreateAsync(_h, 2, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var peer = await rig.AddPeerAsync(participant, rig.Peers[0]);
        var own = await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[1].Employment, dueDate = Iso(rig.Today.AddDays(100)) }, Ct);
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);
        var self = await rig.AssignmentAsync(participant, "self", rig.Subject);
        var entries = await AuditAsync(peer);

        var version = await _h.ScalarAsync<long>("select row_version from hrm.review_cycles where id = $1", Ct, rig.Cycle);
        var moved = await _h.PutAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}", new
        {
            rowVersion = version,
            phases = new Dictionary<string, string>
            {
                ["goal_setting"] = Iso(rig.Today.AddDays(20)), ["self_review"] = Iso(rig.Today.AddDays(200)), ["manager_review"] = Iso(rig.Today.AddDays(210)), ["calibration_input"] = Iso(rig.Today.AddDays(330)), ["sign_off"] = Iso(rig.Today.AddDays(345)),
            },
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        Assert.Equal(rig.Today.AddDays(200), await DueAsync(self));
        Assert.Equal(rig.Today.AddDays(210), await DueAsync(peer));
        Assert.Equal(rig.Today.AddDays(100), await DueAsync(own.Json.GetProperty("id").GetGuid())); // a date of its own stays
        Assert.Equal(entries, await AuditAsync(peer)); // nothing about a review nobody may follow
    }

    private Task<DateOnly> DueAsync(Guid assignment) => _h.ScalarAsync<DateOnly>("select due_date from hrm.review_assignments where id = $1", Ct, assignment);

    private Task<long> AuditAsync(Guid assignment) => _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.review_assignments' and entity_id = $1", Ct, assignment);

    /// <summary>R-3867: the peer finds the notice in their own list; there is no message in the log administrators read, nothing in the event or the job's log beyond the round, no change-log entry, and no rule can add a reader.</summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_04_a_request_for_feedback_is_told_to_the_rater_alone_and_nowhere_can_anybody_else_find_who_was_asked()
    {
        var rig = await ReviewRig.CreateAsync(_h, 2, 2);
        await SettingAsync(rig, ["7"]);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var assignment = await rig.AddPeerAsync(participant, rig.Peers[0]);
        var entries = await AuditAsync(assignment);
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var first = await RunAsync(jobs);
        Assert.Equal(Sorted(rig.Peers[0].User), await ToldAsync(PerformanceEvents.FeedbackWaiting, rig.Cycle));
        Assert.DoesNotContain(rig.Peers[0].User, await ToldAsync(PerformanceEvents.ReviewWaiting, rig.Cycle));
        _h.Clock.Advance(TimeSpan.FromDays(313)); // seven days before the manager reviews are due
        var second = await RunAsync(jobs);
        Assert.Equal(Sorted(rig.Peers[0].User), await ToldAsync(PerformanceEvents.FeedbackReminder, rig.Cycle));

        // Neither the subject nor the review stands in the event.
        var payloads = await _h.ScalarAsync<string>("select string_agg(payload::text, ' ') from hrm.outbox_messages where event_type = any($1) and aggregate_id = $2", Ct, new[] { PerformanceEvents.FeedbackWaiting, PerformanceEvents.FeedbackReminder }, rig.Cycle);
        foreach (var hidden in new[] { rig.Subject.Employment, rig.Subject.User, participant, assignment, rig.Peers[0].Employment })
        {
            Assert.DoesNotContain(hidden.ToString(), payloads, StringComparison.OrdinalIgnoreCase);
        }

        // The job's log has no number of them, and the change log no entry about the review.
        var log = string.Join('\n', (await jobs.LogsAsync(first, Ct)).Concat(await jobs.LogsAsync(second, Ct)));
        Assert.DoesNotContain("feedback", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("review phase reminders raised", log, StringComparison.Ordinal);
        Assert.Equal(entries, await AuditAsync(assignment));

        // Delivered: an item of their own list, and no message of any channel, although the person has an e-mail address; the named reviewers get theirs as usual.
        // A rule that stands in the database all the same (written before the notice became private, or by hand) adds nobody (R-3886).
        await _h.ExecAsync("""
            insert into ntf.subscriptions (id, event_code, company_id, audience, channels, is_mandatory, name, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), code, $1, jsonb_build_object('users', jsonb_build_array($2::uuid)), array['in_app', 'email'], false, 'Follow', now(), $2, now(), $2
            from unnest(array['hrm.review.feedback_waiting', 'hrm.review.feedback_reminder', 'hrm.review.waiting']) code
            """, Ct, rig.Company, rig.Admin);
        await DeliverAsync(jobs, rig.Cycle);
        Assert.Equal(["hrm.review.waiting"], await _h.ScalarAsync<string[]>("select array_agg(distinct event_code) from ntf.in_app_items where user_id = $1 and event_code like 'hrm.review.%'", Ct, rig.Admin)); // the rule of an ordinary notice works

        foreach (var code in new[] { "hrm.review.feedback_waiting", "hrm.review.feedback_reminder" })
        {
            Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2", Ct, rig.Peers[0].User, code));
            Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where event_code = $1", Ct, code));
        }

        Assert.True(await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where event_code = 'hrm.review.waiting' and user_id = $1", Ct, rig.Manager.User) > 0);

        // No rule of the customer can add a reader.
        var rule = await _h.PostAsync(rig.Admin, "/api/ntf/rules", new { name = "Follow", eventCode = "hrm.review.feedback_waiting", audience = new { users = new[] { rig.Admin }, roles = Array.Empty<string>() }, channels = new[] { "in_app" }, mandatory = false }, Ct);
        Assert.Equal("errors.notification.event_private", rule.Text("title"));
    }
}
