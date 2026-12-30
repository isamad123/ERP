#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Pipelines, the board and the movement of applications through the real API and PostgreSQL (slice S1.66b item 9; FR-HRM-REC-05): an application with no stage stands in the
/// first one, a move needs what its stage requires (and a knockout the recruiter has not looked at blocks every move), each move is in the history and queues the candidate's
/// message only when it commits, automatic rejection exists only where the pipeline switched it on and names its rule, a rejection takes a code of the option list.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-05")]
public sealed class PipelineTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string R = PartBRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> BoardAsync(PartBRig rig)
    {
        var board = await _h.GetAsync(rig.Recruiter, $"{R}/postings/{rig.Posting.Posting}/board", Ct);
        Assert.True(board.Status == HttpStatusCode.OK, board.Body);
        return board.Json;
    }

    [Fact]
    public async Task FR_HRM_REC_05_an_application_with_no_stage_stands_in_the_first_column_of_the_board_and_a_stage_move_goes_to_the_history()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        var board = await BoardAsync(rig);
        var columns = board.GetProperty("columns");
        Assert.Equal(3, columns.GetArrayLength());
        Assert.Equal(1, columns[0].GetProperty("count").GetInt32());
        Assert.Equal(application, columns[0].GetProperty("cards")[0].GetProperty("id").GetGuid());
        Assert.Equal("Ayesha", columns[0].GetProperty("cards")[0].GetProperty("candidate").GetProperty("firstName").GetString()); // the recruiter role reads candidate names

        var moved = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        Assert.Equal(rig.Interview, moved.Json.GetProperty("stageId").GetGuid());
        var history = await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/history", Ct);
        var item = history.Json.GetProperty("items")[0];
        Assert.Equal(("move", rig.Screening, rig.Interview), (item.GetProperty("kind").GetString(), item.GetProperty("fromStageId").GetGuid(), item.GetProperty("toStageId").GetGuid()));
        Assert.Equal("Screening", item.GetProperty("from").GetProperty("en").GetString());

        // The same stage again, and a stage that is not the pipeline's, are refused.
        var again = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { stageId = rig.Interview, rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        var stranger = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { stageId = Guid.NewGuid(), rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stranger.Status);
        Assert.Equal(0, (await BoardAsync(rig)).GetProperty("columns")[0].GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_REC_05_a_stage_cannot_be_left_until_what_it_requires_is_done_and_the_refusal_names_what_is_missing()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        Assert.True((await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status == HttpStatusCode.OK);

        var blocked = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Contains("errors.hrm.pipeline.actions_missing", blocked.Body, StringComparison.Ordinal);
        Assert.Contains("interview_completed", blocked.Body, StringComparison.Ordinal);
        Assert.Contains("scorecards_submitted", blocked.Body, StringComparison.Ordinal);

        var interview = await rig.InterviewAsync(application);
        Assert.True((await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/complete", new { rowVersion = await rig.VersionAsync("interviews", interview) }, Ct)).Status == HttpStatusCode.OK);
        var stillBlocked = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Contains("scorecards_submitted", stillBlocked.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("interview_completed", stillBlocked.Body, StringComparison.Ordinal);

        Assert.True((await rig.SubmitCardAsync(rig.First, await rig.CardOfAsync(interview, rig.First))).Status == HttpStatusCode.OK);
        Assert.True((await rig.SubmitCardAsync(rig.Second, await rig.CardOfAsync(interview, rig.Second), 2, 2, "no")).Status == HttpStatusCode.OK);
        var done = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application), reason = "Panel finished" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(rig.Decision, done.Json.GetProperty("stageId").GetGuid());
        // A recommendation never moved it: the move above was the recruiter's own.
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.application_stage_history where application_id = $1 and kind = 'move'", Ct, application));
    }

    /// <summary>Who applied for a posting does nothing as staff on its applications: known by an employment without a sign-in, and by a candidate record merged into another (R-3959).</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_05_FR_XM_32_X4_R3959_who_applied_for_a_posting_does_nothing_as_staff_on_its_applications(bool elsewhere, bool merged)
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (own, candidate, _) = await rig.ApplyAsync();
        var (rival, rivalCandidate, _) = await rig.ApplyAsync();
        var (rejected, rejectedCandidate, _) = await rig.ApplyAsync();
        var (waiting, _, _) = await rig.ApplyAsync(review: true);
        async Task<Answer> PostAsync(Guid user, Guid application, string step) =>
            await _h.PostAsync(user, $"{R}/applications/{application}/{step}", new { reasonCode = "not_a_fit", reason = "TEST", decision = "reject", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(rig.Recruiter, rejected, "reject")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(rig.Recruiter, rival, "move")).Status);
        var interview = await rig.InterviewAsync(rival);
        Assert.Equal(HttpStatusCode.OK, (await rig.SubmitCardAsync(rig.First, await rig.CardOfAsync(interview, rig.First))).Status);
        var card = await rig.CardOfAsync(interview, rig.First);

        // An assessment and a reference check of the rival, each a record that carries files.
        var assessed = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{rival}/assessments", new { kind = "test", provider = "TEST", score = 7, maxScore = 10 }, Ct);
        Assert.True(assessed.Status == HttpStatusCode.Created, assessed.Body);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Recruiter, $"{R}/applications/{rival}/reference-consents", new { action = "given", note = "Agreed by telephone, noted by the recruiter" }, Ct)).Status);
        var checkedBy = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{rival}/reference-checks", new { kind = "reference", contact = new { name = "Mr Referee", relationship = "Former manager", email = "referee@example.test" } }, Ct);
        Assert.True(checkedBy.Status == HttpStatusCode.Created, checkedBy.Body);

        var applicant = await _h.UserAsync(Ct, null, "hr_admin");
        var employment = (Guid)(await _h.RowAsync("hrm.employments", rig.Company, new Dictionary<string, object?> { ["status"] = "active" }, Ct))["id"]!;
        await _h.LinkAsync(employment, applicant, elsewhere, Ct);
        var before = await _h.GetAsync(applicant, $"{R}/applications/{rival}/scorecards", Ct);
        Assert.True(before.Status == HttpStatusCode.OK, before.Body); // nobody's application yet
        if (merged)
        {
            await using var o = await _h.OwnerAsync(ct: Ct);
            await CareersSupport.ExecAsync(o, """
                insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, employment_id, merged_into_id, merged_at, created_at, created_by, updated_at, updated_by, row_version)
                select gen_random_uuid(), 'Ayesha', 'Khan', 'm-' || email, sha256(id::text::bytea), 'internal', now(), $2, id, now(), now(), created_by, now(), updated_by, 1 from hrm.candidates where id = $1
                """, Ct, candidate, employment);
        }
        else
        {
            await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, candidate, employment);
        }

        void Refused(Answer answer)
        {
            Assert.True(answer.Status == HttpStatusCode.Forbidden, answer.Body);
            Assert.Contains("errors.hrm.recruitment.own_posting", answer.Body, StringComparison.Ordinal);
        }

        foreach (var (application, step) in new[] { (own, "move"), (own, "reject"), (own, "withdraw"), (rival, "move"), (rival, "reject"), (rival, "withdraw"), (rejected, "reopen"), (waiting, "review") })
        {
            Refused(await PostAsync(applicant, application, step));
        }

        foreach (var path in new[] { $"applications/{rival}/scorecards", $"applications/{own}/scorecards", $"applications/{own}/history", $"scorecards/{card}", $"applications/{own}/assessments", $"applications/{own}/reference-checks", $"postings/{rig.Posting.Posting}/compare",
            $"interviews/{interview}", $"interviews/{interview}/calendar", $"interviews?applicationId={rival}" })
        {
            Refused(await _h.GetAsync(applicant, $"{R}/{path}", Ct));
        }

        // The page of an application, the candidate's page, resume, identifier, duplicates and merging; and nobody erases somebody who applied beside them, or themselves.
        foreach (var path in new[] { $"applications/{own}", $"applications/{rival}", $"candidates/{candidate}", $"candidates/{rivalCandidate}", $"candidates/{rivalCandidate}/duplicates", $"candidate-merges/preview?sourceId={rivalCandidate}&targetId={rejectedCandidate}",
            $"applications?postingId={rig.Posting.Posting}", $"candidates?postingId={rig.Posting.Posting}" })
        {
            Refused(await _h.GetAsync(applicant, $"{R}/{path}", Ct));
        }

        Refused(await _h.PostAsync(applicant, $"{R}/candidates/{rivalCandidate}/national-id/reveal", null, Ct));
        Refused(await _h.PostAsync(applicant, $"{R}/candidate-merges", new { sourceId = rivalCandidate, targetId = rejectedCandidate, reason = "TEST" }, Ct));
        Refused(await _h.PostAsync(applicant, $"{R}/applications/{rival}/parse", null, Ct));
        Refused(await _h.PostAsync(applicant, $"{R}/applications/{rival}/parse/confirm", new { fields = new[] { "phone" }, rowVersion = await rig.VersionAsync("applications", rival) }, Ct));
        foreach (var other in new[] { candidate, rivalCandidate, rejectedCandidate })
        {
            Refused(await _h.PostAsync(applicant, $"{R}/candidates/{other}/erase", new { reason = "TEST" }, Ct));
        }

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.candidates where id = any($1) and anonymised_at is not null", Ct, new[] { candidate, rivalCandidate, rejectedCandidate }));
        foreach (var list in new[] { "applications", "candidates" })
        {
            var shown = await _h.GetAsync(applicant, $"{R}/{list}?companyId={rig.Company}", Ct);
            Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
            Assert.Equal(0, shown.Json.GetProperty("total").GetInt32());
            Assert.Equal(4, (await _h.GetAsync(rig.Admin, $"{R}/{list}?companyId={rig.Company}", Ct)).Json.GetProperty("total").GetInt32());
        }

        foreach (var (type, owner) in new[] { ("hrm.applications", rival), ("hrm.assessments", assessed.Json.GetProperty("id").GetGuid()), ("hrm.reference_checks", checkedBy.Json.GetProperty("id").GetGuid()) })
        {
            var files = $"/api/doc/attachments?ownerType={type}&ownerId={owner}";
            var others = await _h.GetAsync(rig.Admin, files, Ct);
            Assert.True(others.Status == HttpStatusCode.OK, type + ": " + others.Body);
            Assert.True((await _h.GetAsync(applicant, files, Ct)).Status != HttpStatusCode.OK, type);
        }

        var month = $"{R}/interviews?from={Uri.EscapeDataString(_h.Clock.UtcNow.AddDays(-2).ToString("O"))}&pageSize=100";
        Assert.DoesNotContain(interview.ToString(), (await _h.GetAsync(applicant, month, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(interview.ToString(), (await _h.GetAsync(rig.Admin, month, Ct)).Body, StringComparison.Ordinal);

        // Until when the job stays open is another person's to say, by the posting or by its requisition.
        var requisition = await _h.ScalarAsync<Guid>("select requisition_id from hrm.job_postings where id = $1", Ct, rig.Posting.Posting);
        Refused(await _h.PostAsync(applicant, $"{R}/postings/{rig.Posting.Posting}/close", new { rowVersion = await rig.VersionAsync("job_postings", rig.Posting.Posting) }, Ct));
        Refused(await _h.PutAsync(applicant, $"{R}/postings/{rig.Posting.Posting}", new { closesAt = _h.Clock.UtcNow.AddDays(1), rowVersion = await rig.VersionAsync("job_postings", rig.Posting.Posting) }, Ct));
        Refused(await _h.PostAsync(applicant, $"{R}/requisitions/{requisition}/close", new { reason = "TEST", rowVersion = await rig.VersionAsync("requisitions", requisition) }, Ct));

        // The board stays, without names and scores; for somebody else nothing changed.
        var board = await _h.GetAsync(applicant, $"{R}/postings/{rig.Posting.Posting}/board", Ct);
        Assert.True(board.Status == HttpStatusCode.OK, board.Body);
        Assert.DoesNotContain("average", board.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Ayesha", board.Body, StringComparison.Ordinal);
        Assert.Contains("average", (await _h.GetAsync(rig.Admin, $"{R}/postings/{rig.Posting.Posting}/board", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(rig.Recruiter, own, "move")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(rig.Recruiter, waiting, "review")).Status);
        var erased = await _h.PostAsync(rig.Admin, $"{R}/candidates/{rejectedCandidate}/erase", new { reason = "asked" }, Ct);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
    }

    [Fact]
    public async Task FR_HRM_REC_05_a_knockout_waiting_for_review_blocks_every_move_until_the_recruiter_has_looked()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync(review: true);
        var blocked = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Contains("errors.hrm.pipeline.review_pending", blocked.Body, StringComparison.Ordinal);
        var interviewRefused = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/interviews", new { startsAt = _h.Clock.UtcNow.AddDays(1), endsAt = _h.Clock.UtcNow.AddDays(1).AddHours(1), mode = "virtual", panel = new[] { rig.First.Employment } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, interviewRefused.Status);

        var kept = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/review", new { decision = "keep", reason = "Answer is fine", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_05_the_candidate_is_written_to_when_a_stage_with_a_message_receives_the_application_and_not_when_the_move_fails()
    {
        var rig = await PartBRig.CreateAsync(_h);
        // The first stage notifies; the move to it from a later stage queues the e-mail in the move's own transaction.
        var (application, _, email) = await rig.ApplyAsync();
        Assert.True((await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status == HttpStatusCode.OK);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.stage_update'", Ct, email)); // the interview stage carries no message

        // A refused move (the stage needs more) queues nothing for the stage it would have entered.
        var refused = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { stageId = rig.Screening, rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(refused.Status is HttpStatusCode.Conflict, refused.Body); // leaving the interview stage needs the interview done first
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.stage_update'", Ct, email));

        // Back to screening is allowed once the interview stage's requirements are met (a recruiter may move an application back): meet them, then move.
        var interview = await rig.InterviewAsync(application);
        await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/complete", new { rowVersion = await rig.VersionAsync("interviews", interview) }, Ct);
        await rig.SubmitCardAsync(rig.First, await rig.CardOfAsync(interview, rig.First));
        await rig.SubmitCardAsync(rig.Second, await rig.CardOfAsync(interview, rig.Second));
        var back = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { stageId = rig.Screening, rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.stage_update' and status = 'queued'", Ct, email));
        var text = await _h.ScalarAsync<string>("select payload ->> 'body' from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.stage_update'", Ct, email);
        Assert.Contains("We are reviewing your application.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_REC_05_automatic_rejection_is_off_unless_the_pipeline_switches_it_on_and_then_names_the_rule_that_fired()
    {
        var rig = await PartBRig.CreateAsync(_h, autoReject: false);
        var (application, _, _) = await rig.ApplyAsync();
        Assert.True((await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status == HttpStatusCode.OK);
        var interview = await rig.InterviewAsync(application);
        await _h.PostAsync(rig.Recruiter, $"{R}/interviews/{interview}/complete", new { rowVersion = await rig.VersionAsync("interviews", interview) }, Ct);
        var low = await rig.SubmitCardAsync(rig.First, await rig.CardOfAsync(interview, rig.First), 1, 1, "strong_no");
        Assert.Equal("False", low.Json.GetProperty("autoRejected").ToString());
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));

        // Switched on: the next low figure rejects, and the history names the metric, the limit and the figure it saw.
        var pipeline = await _h.GetAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", Ct);
        var on = await _h.PutAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", new { autoRejectEnabled = true, rowVersion = pipeline.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        var second = await rig.SubmitCardAsync(rig.Second, await rig.CardOfAsync(interview, rig.Second), 1, 1, "strong_no");
        Assert.Equal("True", second.Json.GetProperty("autoRejected").ToString());
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
        var rule = await _h.ScalarAsync<string>("select rule::text from hrm.application_stage_history where application_id = $1 and kind = 'auto_reject'", Ct, application);
        using var doc = JsonDocument.Parse(rule);
        Assert.Equal("scorecard_average", doc.RootElement.GetProperty("metric").GetString());
        Assert.Equal(2m, doc.RootElement.GetProperty("value").GetDecimal());
        Assert.Equal(1m, doc.RootElement.GetProperty("seen").GetDecimal());
        Assert.Equal("below_threshold", await _h.ScalarAsync<string>("select reject_reason_code from hrm.applications where id = $1", Ct, application));
    }

    [Fact]
    public async Task FR_HRM_REC_05_a_rejection_takes_a_code_of_the_reasons_list_can_be_reopened_and_a_withdrawn_application_stays_withdrawn()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        var bad = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reject", new { reasonCode = "made_up", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.hrm.application.reason_unknown", bad.Body, StringComparison.Ordinal);
        var rejected = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reject", new { reasonCode = "not_a_fit", reason = "Experience too short", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", rejected.Json.GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status);
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // the history is read in the order of its times
        var reopenNoReason = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reopen", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, reopenNoReason.Status);
        var reopened = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reopen", new { reason = "Second look", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(reopened.Status == HttpStatusCode.OK, reopened.Body);
        Assert.Equal("active", reopened.Json.GetProperty("status").GetString());
        _h.Clock.Advance(TimeSpan.FromSeconds(1));

        var withdrawn = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/withdraw", new { reason = "Took another job", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reopen", new { reason = "x", rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status);
        var kinds = (await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/history", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("kind").GetString()).ToList();
        Assert.Equal(["reject", "reopen", "withdraw"], kinds);

        // The history is append-only: the database refuses a change.
        await using var c = await _h.OwnerAsync(ct: Ct);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.application_stage_history set reason = 'edited' where application_id = $1", Ct, application));
    }

    [Fact]
    public async Task FR_HRM_REC_05_only_those_with_the_permission_set_up_pipelines_and_a_stage_set_is_checked()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, R + "/pipelines", new { companyId = rig.Company, code = "x", name = new { en = "X" }, stages = new[] { new { code = "a", name = new { en = "A" } } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"{R}/postings/{rig.Posting.Posting}/board", Ct)).Status);

        var invalid = await _h.PostAsync(rig.Admin, R + "/pipelines", new { companyId = rig.Company, code = "bad" + Guid.NewGuid().ToString("N")[..5], name = new { en = "Bad" }, stages = new object[] { new { code = "a", name = new { en = "A" }, requiredActions = new[] { "invented" } } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        var twoDefaults = await _h.PostAsync(rig.Admin, R + "/pipelines", new { companyId = rig.Company, code = "second" + Guid.NewGuid().ToString("N")[..5], name = new { en = "Second" }, isDefault = true, stages = new[] { new { code = "only", name = new { en = "Only" } } } }, Ct);
        Assert.True(twoDefaults.Status == HttpStatusCode.Created, twoDefaults.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pipelines where company_id = $1 and is_default and not is_deleted", Ct, rig.Company)); // the earlier default gave way

        // A stage that applications refer to is retired, never deleted.
        var (application, _, _) = await rig.ApplyAsync();
        var current = await _h.GetAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", Ct);
        var madeDefault = await _h.PutAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", new { isDefault = true, rowVersion = current.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(madeDefault.Status == HttpStatusCode.OK, madeDefault.Body);
        Assert.True((await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct)).Status == HttpStatusCode.OK);
        var latest = await _h.GetAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", Ct);
        var keep = latest.Json.GetProperty("stages").EnumerateArray().Skip(1).Select(s => new { id = s.GetProperty("id").GetGuid(), code = s.GetProperty("code").GetString(), name = new { en = s.GetProperty("code").GetString() } }).ToArray();
        var shrunk = await _h.PutAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", new { stages = keep, rowVersion = latest.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(shrunk.Status == HttpStatusCode.OK, shrunk.Body);
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.pipeline_stages where pipeline_id = $1", Ct, rig.Pipeline));
        Assert.False(await _h.ScalarAsync<bool>("select active from hrm.pipeline_stages where id = $1", Ct, rig.Screening)); // history refers to it: retired, not deleted
    }
}
