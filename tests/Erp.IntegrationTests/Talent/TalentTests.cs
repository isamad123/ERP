#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Performance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Talent;

/// <summary>
/// Calibration, the 9-box grid, continuous feedback, one-on-ones and improvement plans of slice S1.73c through the real API pipeline, the real access engine, the real workflow engine and a real PostgreSQL
/// (FR-HRM-PRF-05, PRF-06, PRF-07, PRF-08, FR-XM-32). The people and the signed-off review come from <see cref="ReviewRig"/>; ratings and bands are test entries, none is built into the product.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TalentTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = ReviewRig.P;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<Guid> PendingTaskAsync(Guid document) =>
        await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1", Ct, document);

    // ------------------------------------------------------------------ calibration

    [Fact]
    public async Task FR_HRM_PRF_05_a_calibration_is_a_new_row_that_waits_for_hr_and_the_reviews_own_rating_is_never_changed()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        await rig.SignedOffAsync(participant); // manager score 4.25, final rating "4" by hand
        var cal = $"{P}/cycles/{rig.Cycle}/calibration";

        var view = await _h.GetAsync(rig.Hr, cal, Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        Assert.Equal(1, view.Json.GetProperty("total").GetInt32());
        Assert.Equal(1, view.Json.GetProperty("counts").GetProperty("4").GetInt32());
        Assert.Equal(1, view.Json.GetProperty("byManager").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Subject.User, cal, Ct)).Status); // the person reviewed has no part in calibration
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, cal + "/adjustments", new { participantId = participant, newRating = "5", reason = "me" }, Ct)).Status);

        // A rating outside the form's scale, the rating already in force and a missing reason are refused.
        Assert.Equal("errors.hrm.talent.unknown_band", (await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "9", reason = "x" }, Ct)).Json.GetProperty("errors").GetProperty("newRating")[0].GetString());
        Assert.Equal("errors.hrm.talent.same_rating", (await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "4", reason = "x" }, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "5" }, Ct)).Status);

        // The customer's guideline: at most 0 percent may hold rating 5, enforced.
        var guideline = await _h.PutAsync(rig.Hr, cal + "/guideline", new { guideline = new { enforce = true, ratings = new[] { new { rating = "5", maxPercent = 0 }, new { rating = "4", maxPercent = 100 } } } }, Ct);
        Assert.True(guideline.Status == HttpStatusCode.OK, guideline.Body);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, cal + "/guideline", new { guideline = new { enforce = true, ratings = new[] { new { rating = "5", maxPercent = 150 } } } }, Ct)).Status);

        var proposed = await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "5", reason = "Delivered the largest project of the year" }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.Accepted, proposed.Body);
        var adjustment = proposed.Json.GetProperty("adjustmentId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "3", reason = "again" }, Ct)).Status);
        Assert.Equal(1, (await _h.GetAsync(rig.Hr, cal, Ct)).Json.GetProperty("pending").GetArrayLength());

        // HR approves, but the guideline the customer set is enforced: the approval is refused and nothing changes.
        var task = await PendingTaskAsync(adjustment);
        var refused = await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, refused.Status);
        Assert.Contains("guideline_broken", refused.Body, StringComparison.Ordinal);
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.calibration_adjustments where id = $1", Ct, adjustment));

        // Without enforcement the approval goes through: the effective rating is the new one, the review's own rating and score stay.
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, cal + "/guideline", new { guideline = new { enforce = false, ratings = new[] { new { rating = "5", maxPercent = 0 } } } }, Ct)).Status);
        var approved = await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await _h.ScalarAsync<string>("select status from hrm.calibration_adjustments where id = $1", Ct, adjustment));
        Assert.Equal("4", await _h.ScalarAsync<string>("select final_rating from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal("4", await _h.ScalarAsync<string>("select original_rating from hrm.calibration_adjustments where id = $1", Ct, adjustment));
        var after = await _h.GetAsync(rig.Hr, cal, Ct);
        Assert.Equal(1, after.Json.GetProperty("counts").GetProperty("5").GetInt32());
        Assert.Equal(1, after.Json.GetProperty("adjusted").GetInt32());
        Assert.Equal(1, after.Json.GetProperty("breaches").GetArrayLength()); // 100 percent hold 5, the limit is 0: shown, not enforced
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.calibration.decided' and aggregate_id = $1", Ct, adjustment));

        // Calibrated once more (G34, R-3886): the newest approved one is in force, for the person and for what follows the review.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        var second = await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "3", reason = "Compared once more" }, Ct);
        Assert.True(second.Status == HttpStatusCode.Accepted, second.Body);
        async Task<string?> InForceAsync() => (await _h.GetAsync(rig.Subject.User, $"{P}/participants/{participant}/results", Ct)).Json.GetProperty("final").GetProperty("inForce").GetString();
        Assert.Equal("5", await InForceAsync());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{await PendingTaskAsync(second.Json.GetProperty("adjustmentId").GetGuid())}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal("3", await InForceAsync());
        Assert.Equal("3", (await _h.GetAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcomes", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("participantId").GetGuid() == participant).GetProperty("ratingInForce").GetString());
        Assert.Equal(1, (await _h.GetAsync(rig.Hr, cal, Ct)).Json.GetProperty("counts").GetProperty("3").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_PRF_05_FR_XM_32_a_rejected_calibration_changes_nothing_and_the_person_calibrated_never_decides()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        await rig.SignedOffAsync(participant);
        var cal = $"{P}/cycles/{rig.Cycle}/calibration";
        var proposed = await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "3", reason = "Calibration against peers" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, proposed.Status);
        var adjustment = proposed.Json.GetProperty("adjustmentId").GetGuid();
        var task = await PendingTaskAsync(adjustment);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Subject.User, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/wf/tasks/{task}/approve", new { }, Ct)).Status); // the proposer never decides

        var rejected = await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{task}/reject", new { comment = "No" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.calibration_adjustments where id = $1", Ct, adjustment));
        var view = await _h.GetAsync(rig.Hr, cal, Ct);
        Assert.Equal(1, view.Json.GetProperty("counts").GetProperty("4").GetInt32());
        Assert.Equal(0, view.Json.GetProperty("adjusted").GetInt32());
        // A new proposal is possible again; the review row never moved.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Hr, cal + "/adjustments", new { participantId = participant, newRating = "5", reason = "Second look" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ 9-box grid

    [Fact]
    public async Task FR_HRM_PRF_06_the_grid_works_out_performance_from_the_final_score_by_the_customers_bands_and_takes_manual_placements()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        await rig.SignedOffAsync(participant); // final score 4.25
        var grid = $"{P}/cycles/{rig.Cycle}/talent-grid";

        Assert.Equal("errors.hrm.talent.no_grid_rules", (await _h.GetAsync(rig.Hr, grid, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, grid + "/rules", new { rules = new { performanceBands = new[] { new { code = "a", minScore = 1 }, new { code = "b", minScore = 1 } }, potentialBands = new[] { "low" } } }, Ct)).Status);
        var rules = new { rules = new { performanceBands = new[] { new { code = "high", minScore = 4 }, new { code = "mid", minScore = 2 }, new { code = "low", minScore = 0 } }, potentialBands = new[] { "low", "high" } } };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, grid + "/rules", rules, Ct)).Status);

        var view = await _h.GetAsync(rig.Hr, grid, Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        var member = view.Json.GetProperty("members").EnumerateArray().Single();
        Assert.Equal("high", member.GetProperty("performanceBand").GetString());
        Assert.Equal("review", member.GetProperty("performanceSource").GetString());
        Assert.Equal(1, view.Json.GetProperty("unplaced").GetInt32());

        var place = $"{grid}/{rig.Subject.Employment}";
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, place, new { potentialBand = "unknown" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, place, new { potentialBand = "high" }, Ct)).Status);
        var placed = await _h.GetAsync(rig.Hr, grid, Ct);
        var cell = placed.Json.GetProperty("cells").EnumerateArray().Single();
        Assert.Equal(("high", "high", 1), (cell.GetProperty("performanceBand").GetString(), cell.GetProperty("potentialBand").GetString(), cell.GetProperty("count").GetInt32()));

        // A performance band set by hand needs a reason and shows as manual, with the worked-out band beside it.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, place, new { potentialBand = "low", performanceBand = "mid" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, place, new { potentialBand = "low", performanceBand = "mid", reason = "Joined a failing project late in the year" }, Ct)).Status);
        var manual = (await _h.GetAsync(rig.Hr, grid, Ct)).Json.GetProperty("members").EnumerateArray().Single();
        Assert.Equal(("mid", "manual", "high"), (manual.GetProperty("performanceBand").GetString(), manual.GetProperty("performanceSource").GetString(), manual.GetProperty("workedOutBand").GetString()));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.talent_placements where cycle_id = $1", Ct, rig.Cycle)); // one row per person and cycle, changed in place

        // Nobody reads or sets the grid without the permission; a line manager has none.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Manager.User, grid, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(rig.Subject.User, place, new { potentialBand = "high" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ feedback and check-ins

    [Fact]
    public async Task FR_HRM_PRF_07_feedback_is_read_by_giver_and_receiver_and_only_further_as_the_giver_chose()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        async Task<Answer> GiveAsync(string visibility, string kind, string body) =>
            await _h.PostAsync(rig.Subject.User, "/api/hrm/feedback", new { toEmploymentId = rig.Manager.Employment, kind, body, visibility }, Ct);

        Assert.Equal(HttpStatusCode.Created, (await GiveAsync("private", "feedback", "Private thanks")).Status);
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync("manager", "feedback", "Visible to the manager's manager")).Status);
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync("shared", "recognition", "Shared recognition")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GiveAsync("loud", "feedback", "x")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GiveAsync("private", "feedback", new string('x', 4001))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, "/api/hrm/feedback", new { toEmploymentId = rig.Subject.Employment, kind = "feedback", body = "to me", visibility = "private" }, Ct)).Status);

        var received = await _h.GetAsync(rig.Manager.User, "/api/hrm/my/feedback", Ct);
        Assert.Equal(3, received.Json.GetProperty("items").GetArrayLength());
        var given = await _h.GetAsync(rig.Subject.User, "/api/hrm/my/feedback?direction=given", Ct);
        Assert.Equal(3, given.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await _h.GetAsync(rig.Boss.User, "/api/hrm/my/feedback", Ct)).Json.GetProperty("items").GetArrayLength());

        // The receiver's line manager reads what the giver let the manager see (and shared); HR reads what was shared; a colleague reads nothing.
        var asBoss = await _h.GetAsync(rig.Boss.User, $"/api/hrm/employments/{rig.Manager.Employment}/feedback", Ct);
        Assert.Equal(HttpStatusCode.OK, asBoss.Status);
        Assert.Equal(["Shared recognition", "Visible to the manager's manager"], asBoss.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("body").GetString()!).Order(StringComparer.Ordinal));
        var asHr = await _h.GetAsync(rig.Hr, $"/api/hrm/employments/{rig.Manager.Employment}/feedback", Ct);
        Assert.Equal(["Shared recognition"], asHr.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("body").GetString()!));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Peers[0].User, $"/api/hrm/employments/{rig.Manager.Employment}/feedback", Ct)).Status);
        // A manager outside the person's line reads nothing of someone else's team.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Manager.User, $"/api/hrm/employments/{rig.Boss.Employment}/feedback", Ct)).Status);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.feedback_entries'", Ct)); // the private text is never copied to the change log
    }

    [Fact]
    public async Task FR_HRM_PRF_07_a_one_on_one_is_planned_by_the_manager_of_a_direct_report_and_both_add_to_its_agenda()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        var today = rig.Today;
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, "/api/hrm/check-ins", new { employeeEmploymentId = rig.Boss.Employment, meetingDate = Iso(today.AddDays(3)), agenda = new[] { "x" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, "/api/hrm/check-ins", new { employeeEmploymentId = rig.Manager.Employment, meetingDate = Iso(today.AddDays(3)) }, Ct)).Status);
        var made = await _h.PostAsync(rig.Manager.User, "/api/hrm/check-ins", new { employeeEmploymentId = rig.Subject.Employment, meetingDate = Iso(today.AddDays(3)), agenda = new[] { "Goals for the quarter" } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("checkInId").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Subject.User, $"/api/hrm/check-ins/{id}/change", new { addAgenda = new[] { "Training request" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, $"/api/hrm/check-ins/{id}/change", new { notes = "mine" }, Ct)).Status); // notes and status are the manager's
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.Boss.User, $"/api/hrm/check-ins/{id}/change", new { addAgenda = new[] { "boss" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/check-ins/{id}/change", new { notes = "Agreed two courses", status = "held" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Subject.User, $"/api/hrm/check-ins/{id}/change", new { addAgenda = new[] { "late" } }, Ct)).Status);

        var mine = (await _h.GetAsync(rig.Subject.User, "/api/hrm/my/check-ins", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("held", mine.GetProperty("status").GetString());
        Assert.Equal(["manager", "employee"], mine.GetProperty("agenda").EnumerateArray().Select(a => a.GetProperty("addedBy").GetString()!));
        Assert.Equal("Agreed two courses", mine.GetProperty("notes").GetString());
        Assert.Equal(0, (await _h.GetAsync(rig.Peers[0].User, "/api/hrm/my/check-ins", Ct)).Json.GetProperty("items").GetArrayLength());
    }

    // ------------------------------------------------------------------ improvement plans

    [Fact]
    public async Task FR_HRM_PRF_08_an_improvement_plan_is_drafted_by_the_manager_activated_by_hr_and_closed_only_when_every_objective_is_answered()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var today = rig.Today;
        var plan = new { employmentId = rig.Subject.Employment, ownerEmploymentId = rig.Manager.Employment, reason = "Targets missed for two quarters", startDate = Iso(today), endDate = Iso(today.AddDays(90)) };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, "/api/hrm/improvement-plans", plan, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.Manager.User, "/api/hrm/improvement-plans", new { employmentId = rig.Boss.Employment, reason = "x", startDate = Iso(today), endDate = Iso(today.AddDays(10)) }, Ct)).Status); // not on the manager's team
        var made = await _h.PostAsync(rig.Manager.User, "/api/hrm/improvement-plans", plan, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("planId").GetGuid();

        var objective = await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/{id}/items", new { kind = "objective", title = "Close 90 percent of tickets in time", dueDate = Iso(today.AddDays(60)) }, Ct);
        Assert.True(objective.Status == HttpStatusCode.Created, objective.Body);
        var item = objective.Json.GetProperty("itemId").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/{id}/items", new { kind = "milestone", title = "Too late", dueDate = Iso(today.AddDays(200)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/{id}/items", new { kind = "review", title = "Month one review", dueDate = Iso(today.AddDays(30)) }, Ct)).Status);

        // The person sees nothing of a draft; the manager does not activate (HR oversight); the person never works on a plan about themself.
        Assert.Equal(0, (await _h.GetAsync(rig.Subject.User, "/api/hrm/my/improvement-plans", Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/{id}/activate", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, $"/api/hrm/improvement-plans/{id}/items", new { kind = "objective", title = "x", dueDate = Iso(today.AddDays(5)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/items/{item}/result", new { status = "met" }, Ct)).Status); // not active yet: no result can be recorded
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"/api/hrm/improvement-plans/{id}/activate", new { }, Ct)).Status);
        Assert.Equal(1, (await _h.GetAsync(rig.Subject.User, "/api/hrm/my/improvement-plans", Ct)).Json.GetProperty("items").GetArrayLength());

        // Closing waits for every objective: open, then met by the manager, then HR records the outcome.
        Assert.Equal("errors.hrm.talent.plan_items_open", (await _h.PostAsync(rig.Hr, $"/api/hrm/improvement-plans/{id}/close", new { outcome = "successful" }, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"/api/hrm/improvement-plans/items/{item}/result", new { status = "met", note = "Reached 93 percent" }, Ct)).Status);
        var extended = await _h.PostAsync(rig.Hr, $"/api/hrm/improvement-plans/{id}/close", new { outcome = "extended", newEndDate = Iso(today.AddDays(120)), note = "Two more weeks" }, Ct);
        Assert.True(extended.Status == HttpStatusCode.OK, extended.Body);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.improvement_plans where id = $1", Ct, id));
        var closed = await _h.PostAsync(rig.Hr, $"/api/hrm/improvement-plans/{id}/close", new { outcome = "successful", note = "Back on track" }, Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.Equal(("completed", "successful"), (await _h.ScalarAsync<string>("select status from hrm.improvement_plans where id = $1", Ct, id), await _h.ScalarAsync<string>("select outcome from hrm.improvement_plans where id = $1", Ct, id)));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"/api/hrm/improvement-plans/{id}/cancel", new { }, Ct)).Status);
        var listed = await _h.GetAsync(rig.Manager.User, "/api/hrm/improvement-plans", Ct);
        Assert.Equal(1, listed.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await _h.GetAsync(rig.Boss.User, $"/api/hrm/improvement-plans?employmentId={rig.Manager.Employment}", Ct)).Json.GetProperty("items").GetArrayLength());
    }
}
