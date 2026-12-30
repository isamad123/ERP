#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Interviews and scorecards through the real API and PostgreSQL (slice S1.66b items 11 and 12; FR-HRM-REC-06, REC-07, BR-13): a panel of current employees, warnings for a
/// panel member who is busy, the calendar file for the panel and the candidate, a reschedule that asks for the panel's answers again, blind scoring refused by the server (not
/// hidden by a screen), a submitted scorecard that never changes, and a recommendation that moves nothing.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-07")]
public sealed class InterviewScorecardTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string R = PartBRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_HRM_REC_06_an_interview_takes_a_panel_of_current_employees_warns_when_a_member_is_busy_and_tells_the_panel_and_the_candidate()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, email) = await rig.ApplyAsync();
        var start = _h.Clock.UtcNow.AddDays(3);
        var first = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/interviews", new { startsAt = start, endsAt = start.AddHours(1), mode = "in_person", location = "Room 4, Lahore; floor 2", panel = new[] { rig.First.Employment, rig.Second.Employment }, templateId = rig.Template }, Ct);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        var interview = first.Json.GetProperty("id").GetGuid();
        Assert.Equal(1, first.Json.GetProperty("round").GetInt32());

        // The candidate's e-mail carries the calendar file; the panel members are told through their user links (the notice names no candidate).
        var payload = await _h.ScalarAsync<string>("select payload::text from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.interview_invited'", Ct, email);
        using var doc = JsonDocument.Parse(payload);
        var calendar = doc.RootElement.GetProperty("calendar").GetString()!;
        Assert.Contains("BEGIN:VEVENT", calendar, StringComparison.Ordinal);
        Assert.Contains("LOCATION:Room 4\\, Lahore\\; floor 2", calendar, StringComparison.Ordinal);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.interview.panel_invited' and aggregate_id = $1", Ct, interview));
        Assert.DoesNotContain("Ayesha", await _h.ScalarAsync<string>("select string_agg(payload::text, ' ') from hrm.outbox_messages where event_type = 'hrm.interview.panel_invited' and aggregate_id = $1", Ct, interview), StringComparison.Ordinal);

        // A second interview at an overlapping time puts a warning for a busy panel member, and still goes ahead.
        var (other, _, _) = await rig.ApplyAsync();
        var overlap = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{other}/interviews", new { startsAt = start.AddMinutes(30), endsAt = start.AddMinutes(90), mode = "virtual", link = "https://meet.example.test/x", panel = new[] { rig.First.Employment } }, Ct);
        Assert.True(overlap.Status == HttpStatusCode.Created, overlap.Body);
        Assert.Contains(overlap.Json.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("kind").GetString() == "interview" && w.GetProperty("interviewId").GetGuid() == interview);

        // The calendar file is served to the panel and to the recruiter, to nobody else.
        var asPanel = await _h.GetAsync(rig.First.User, $"{R}/interviews/{interview}/calendar", Ct);
        Assert.Equal(HttpStatusCode.OK, asPanel.Status);
        Assert.StartsWith("BEGIN:VCALENDAR", asPanel.Body, StringComparison.Ordinal);
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"{R}/interviews/{interview}/calendar", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"{R}/interviews/{interview}", Ct)).Status);

        // A panel member sees their interview with the candidate's name and typed profile, and answers it.
        var mine = await _h.GetAsync(rig.First.User, $"{R}/interviews?mine=true", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Contains(mine.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == interview && i.GetProperty("candidate").GetProperty("lastName").GetString() == "Khan");
        var accepted = await _h.PostAsync(rig.First.User, $"{R}/interviews/{interview}/respond", new { response = "accepted" }, Ct);
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(stranger, $"{R}/interviews/{interview}/respond", new { response = "accepted" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_06_a_reschedule_needs_a_reason_counts_resets_the_panel_replies_and_tells_everyone_again()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, email) = await rig.ApplyAsync();
        var interview = await rig.InterviewAsync(application, minutesAgo: -2880); // two days ahead
        await _h.PostAsync(rig.First.User, $"{R}/interviews/{interview}/respond", new { response = "accepted" }, Ct);
        var version = await rig.VersionAsync("interviews", interview);
        var start = _h.Clock.UtcNow.AddDays(4);

        var noReason = await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/reschedule", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", link = "https://meet.example.test/new", rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        var moved = await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/reschedule", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", link = "https://meet.example.test/new", reason = "Candidate asked", rowVersion = version }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        Assert.Equal(1, moved.Json.GetProperty("rescheduleCount").GetInt32());
        Assert.Equal("pending", moved.Json.GetProperty("panel")[0].GetProperty("response").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.interview.panel_changed' and aggregate_id = $1 and payload ->> 'change' = 'rescheduled'", Ct, interview) / 2); // two members
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.interview_invited'", Ct, email)); // the first invitation and the new one

        var cancelled = await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/cancel", new { reason = "Role on hold", rowVersion = await rig.VersionAsync("interviews", interview) }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.interview_cancelled'", Ct, email));
        var late = await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/reschedule", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", reason = "again", rowVersion = await rig.VersionAsync("interviews", interview) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        // A cancelled interview stays cancelled and is never deleted (database rule).
        await using var c = await _h.OwnerAsync(ct: Ct);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.interviews set status = 'scheduled' where id = $1", Ct, interview));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.interviews where id = $1", Ct, interview));
    }

    /// <summary>A member of the panel who applied for the posting themselves reads nothing of the interview and may only say that they do not come (R-3959).</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_06_FR_XM_32_X4_R3959_an_interviewer_who_applied_for_the_posting_only_declines()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (rival, _, _) = await rig.ApplyAsync();
        var interview = await rig.InterviewAsync(rival);
        var mine = $"{R}/interviews?mine=true";
        Assert.Contains(interview.ToString(), (await _h.GetAsync(rig.First.User, mine, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(interview.ToString(), (await _h.GetAsync(rig.First.User, $"{R}/my/scorecards", Ct)).Body, StringComparison.Ordinal);

        var (_, own, _) = await rig.ApplyAsync();
        await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, own, rig.First.Employment);
        foreach (var path in new[] { mine, $"{R}/my/scorecards" })
        {
            var list = await _h.GetAsync(rig.First.User, path, Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            Assert.DoesNotContain(interview.ToString(), list.Body, StringComparison.Ordinal);
            Assert.Contains(interview.ToString(), (await _h.GetAsync(rig.Second.User, path, Ct)).Body, StringComparison.Ordinal);
        }

        foreach (var answer in new[]
        {
            await _h.GetAsync(rig.First.User, $"{R}/interviews/{interview}", Ct),
            await _h.GetAsync(rig.First.User, $"{R}/interviews/{interview}/calendar", Ct),
            await _h.PostAsync(rig.First.User, $"{R}/interviews/{interview}/respond", new { response = "accepted" }, Ct),
        })
        {
            Assert.True(answer.Status == HttpStatusCode.Forbidden, answer.Body);
            Assert.Contains("errors.hrm.recruitment.own_posting", answer.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.First.User, $"{R}/interviews/{interview}/respond", new { response = "declined" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Second.User, $"{R}/interviews/{interview}/respond", new { response = "accepted" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_06_the_panel_must_be_current_employees_of_the_company_and_an_interviewer_with_leave_gets_a_warning()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        var start = _h.Clock.UtcNow.AddDays(5);
        var foreign = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/interviews", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", panel = new[] { Guid.NewGuid() } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        var badTimes = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/interviews", new { startsAt = start, endsAt = start.AddMinutes(-5), mode = "virtual", panel = new[] { rig.First.Employment } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badTimes.Status);
        var badLink = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/interviews", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", link = "javascript:alert(1)", panel = new[] { rig.First.Employment } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badLink.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.First.User, $"{R}/applications/{application}/interviews", new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", panel = new[] { rig.First.Employment } }, Ct)).Status);

        // The availability read names a member's approved leave on the day (through the same reader the attendance engine uses).
        var avail = await _h.GetAsync(rig.Recruiter, $"{R}/interviews/availability?applicationId={application}&employments={rig.First.Employment}&from={Uri.EscapeDataString(start.ToString("O"))}&to={Uri.EscapeDataString(start.AddHours(2).ToString("O"))}", Ct);
        Assert.True(avail.Status == HttpStatusCode.OK, avail.Body);
        Assert.Equal(rig.First.Employment, avail.Json.GetProperty("items")[0].GetProperty("employmentId").GetGuid());
    }

    [Fact]
    public async Task BR_13_with_blind_scoring_on_the_server_refuses_another_interviewers_card_until_the_reader_has_submitted_their_own()
    {
        var rig = await PartBRig.CreateAsync(_h, blind: true);
        var (application, _, _) = await rig.ApplyAsync();
        var interview = await rig.InterviewAsync(application);
        var cardOne = await rig.CardOfAsync(interview, rig.First);
        var cardTwo = await rig.CardOfAsync(interview, rig.Second);
        Assert.True(await _h.ScalarAsync<bool>("select blind from hrm.scorecards where id = $1", Ct, cardOne));
        Assert.True((await rig.SubmitCardAsync(rig.First, cardOne, 5, 5, "strong_yes")).Status == HttpStatusCode.OK);

        // The second interviewer has not submitted: the server refuses the first's card and the combined view, by direct call.
        var direct = await _h.GetAsync(rig.Second.User, $"{R}/scorecards/{cardOne}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, direct.Status);
        Assert.Contains("errors.hrm.scorecard.blind_hidden", direct.Body, StringComparison.Ordinal);
        var summary = await _h.GetAsync(rig.Second.User, $"{R}/applications/{application}/scorecards", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, summary.Status);
        // Their own card is theirs to read, a stranger sees nothing, and the recruiter (a reader of all scores) is not held back.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(rig.Second.User, $"{R}/scorecards/{cardTwo}", Ct)).Status);
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"{R}/scorecards/{cardOne}", Ct)).Status);
        var all = await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/scorecards", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.Equal(1, all.Json.GetProperty("aggregate").GetProperty("count").GetInt32());
        Assert.Equal(1, all.Json.GetProperty("outstanding").GetInt32());

        // After submitting their own, the second sees the first's.
        Assert.True((await rig.SubmitCardAsync(rig.Second, cardTwo, 2, 3, "no")).Status == HttpStatusCode.OK);
        var open = await _h.GetAsync(rig.Second.User, $"{R}/scorecards/{cardOne}", Ct);
        Assert.True(open.Status == HttpStatusCode.OK, open.Body);
        var both = await _h.GetAsync(rig.Second.User, $"{R}/applications/{application}/scorecards", Ct);
        Assert.Equal(2, both.Json.GetProperty("aggregate").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_REC_07_the_weighted_result_is_worked_out_at_submission_and_a_submitted_card_never_changes_and_never_moves_the_application()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        var interview = await rig.InterviewAsync(application);
        var card = await rig.CardOfAsync(interview, rig.First);

        var partial = await _h.PostAsync(rig.First.User, $"{R}/scorecards/{card}/submit", new { ratings = new[] { new { competency = "skills", rating = 4m } }, recommendation = "yes", rowVersion = await rig.VersionAsync("scorecards", card) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, partial.Status);
        Assert.Contains("errors.hrm.scorecard.incomplete", partial.Body, StringComparison.Ordinal);
        var off = await _h.PutAsync(rig.First.User, $"{R}/scorecards/{card}", new { ratings = new[] { new { competency = "skills", rating = 9m } }, rowVersion = await rig.VersionAsync("scorecards", card) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, off.Status); // outside the scale
        var unknown = await _h.PutAsync(rig.First.User, $"{R}/scorecards/{card}", new { ratings = new[] { new { competency = "luck", rating = 3m } }, rowVersion = await rig.VersionAsync("scorecards", card) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        var others = await _h.PutAsync(rig.Second.User, $"{R}/scorecards/{card}", new { comment = "mine now", rowVersion = await rig.VersionAsync("scorecards", card) }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, others.Status); // somebody else's card is not theirs

        var done = await rig.SubmitCardAsync(rig.First, card, 4, 2, "strong_no");
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(3.5m, done.Json.GetProperty("overall").GetDecimal()); // (4 x 3 + 2 x 1) / 4
        var again = await _h.PutAsync(rig.First.User, $"{R}/scorecards/{card}", new { comment = "second thoughts", rowVersion = await rig.VersionAsync("scorecards", card) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        await using var c = await _h.OwnerAsync(ct: Ct);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.scorecards set comment = 'edited' where id = $1", Ct, card));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.scorecard_scores set rating = 1 where scorecard_id = $1", Ct, card));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.scorecards where id = $1", Ct, card));

        // A strong "no" recommendation moved nothing; the summary the board shows is the recruiter's alone.
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.application_stage_history where application_id = $1", Ct, application));
        var board = await _h.GetAsync(rig.Recruiter, $"{R}/postings/{rig.Posting.Posting}/board", Ct);
        Assert.Equal("3.5", board.Json.GetProperty("columns")[0].GetProperty("cards")[0].GetProperty("score").GetProperty("average").GetString());
        var compare = await _h.GetAsync(rig.Recruiter, $"{R}/postings/{rig.Posting.Posting}/compare", Ct);
        Assert.True(compare.Status == HttpStatusCode.OK, compare.Body);
        Assert.Equal(1, compare.Json.GetProperty("items")[0].GetProperty("aggregate").GetProperty("count").GetInt32());
        Assert.False(compare.Body.Contains("Good", StringComparison.Ordinal), "the comparison carries no comments"); // side by side results, never an interviewer's words
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.First.User, $"{R}/postings/{rig.Posting.Posting}/compare", Ct)).Status);

        var mineAll = await _h.GetAsync(rig.First.User, $"{R}/my/scorecards?status=submitted", Ct);
        Assert.Single(mineAll.Json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task FR_HRM_REC_07_a_template_used_by_a_scorecard_keeps_its_competencies_and_a_bad_template_is_refused()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        await rig.InterviewAsync(application);
        var templates = await _h.GetAsync(rig.Admin, $"{R}/scorecard-templates?companyId={rig.Company}", Ct);
        var template = templates.Json.GetProperty("items")[0];
        var changed = await _h.PutAsync(rig.Admin, $"{R}/scorecard-templates/{rig.Template}", new { competencies = new[] { new { code = "other", weight = 1, label = new { en = "Other" } } }, rowVersion = template.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, changed.Status);
        Assert.Contains("errors.hrm.scorecard.template_in_use", changed.Body, StringComparison.Ordinal);
        var renamed = await _h.PutAsync(rig.Admin, $"{R}/scorecard-templates/{rig.Template}", new { name = new { en = "Renamed", ur = "نیا نام" }, rowVersion = template.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body);

        var bad = await _h.PostAsync(rig.Admin, R + "/scorecard-templates", new { companyId = rig.Company, code = "bad" + Guid.NewGuid().ToString("N")[..5], name = new { en = "Bad" }, scaleMin = 5, scaleMax = 5, competencies = new[] { new { code = "a", weight = 1, label = new { en = "A" } } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        var noWeight = await _h.PostAsync(rig.Admin, R + "/scorecard-templates", new { companyId = rig.Company, code = "bad" + Guid.NewGuid().ToString("N")[..5], name = new { en = "Bad" }, scaleMin = 1, scaleMax = 5, competencies = new[] { new { code = "a", weight = 0, label = new { en = "A" } } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noWeight.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Recruiter, R + "/scorecard-templates", new { companyId = rig.Company, code = "x", name = new { en = "X" }, scaleMin = 1, scaleMax = 5, competencies = new[] { new { code = "a", weight = 1, label = new { en = "A" } } } }, Ct)).Status);
    }
}
