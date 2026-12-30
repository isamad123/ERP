#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.Hrm.Contracts.Performance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Performance;

/// <summary>
/// Reviews of slice S1.49b through the real API pipeline, the real access engine, the real workflow engine and a real PostgreSQL: FR-HRM-PRF-04 (self, manager, skip-level and peer reviews, peers proposed by the
/// employee and approved by the manager, the rater's own form, minimum respondents, anonymous results), FR-HRM-PRF-09 (sign-off by HR, final score by the form's weights, event, outcomes and eligibility),
/// GHR-02 (ratings are shown only to those who may see them) and FR-XM-32 (nobody signs off or approves for themself). The adversarial anonymity set is in <see cref="AnonymityTests"/>.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = ReviewRig.P;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ assignments

    [Fact]
    public async Task FR_HRM_PRF_04_self_manager_and_skip_level_reviews_are_made_for_every_participant_once_and_only_for_the_types_of_the_cycle()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        Assert.Equal(3, await _h.ScalarAsync<long>("select count(*) from hrm.review_participants where cycle_id = $1", Ct, rig.Cycle));

        // The employee's own review, the manager's and the boss's (the manager's manager: skip level) exist, each once.
        _ = await rig.AssignmentAsync(participant, "self", rig.Subject);
        _ = await rig.AssignmentAsync(participant, "manager", rig.Manager);
        _ = await rig.AssignmentAsync(participant, "skip_level", rig.Boss);
        Assert.Equal(3, await _h.ScalarAsync<long>("select count(*) from hrm.review_assignments where participant_id = $1", Ct, participant));
        var bossParticipant = await rig.ParticipantOfAsync(rig.Boss);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.review_assignments where participant_id = $1", Ct, bossParticipant)); // the boss has only a self review: no manager

        var again = await _h.PostAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/assignments/generate", new { }, Ct);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(0, again.Json.GetProperty("created").GetProperty("self").GetInt32() + again.Json.GetProperty("created").GetProperty("manager").GetInt32() + again.Json.GetProperty("created").GetProperty("skip_level").GetInt32());
        Assert.Equal(3, await _h.ScalarAsync<long>("select count(*) from hrm.review_assignments where participant_id = $1", Ct, participant));

        // A cycle that does not ask for skip-level reviews makes none.
        var small = await ReviewRig.CreateAsync(_h, 0, 0, ["self", "manager"]);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.review_assignments a join hrm.review_participants p on p.id = a.participant_id where p.cycle_id = $1 and a.review_type = 'skip_level'", Ct, small.Cycle));
    }

    [Fact]
    public async Task FR_HRM_PRF_04_the_employee_proposes_peers_the_manager_approves_and_nobody_decides_their_own_proposal()
    {
        var rig = await ReviewRig.CreateAsync(_h, 2, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);

        // The employee may only propose peers (Q2); skip-level and manager reviewers are for the manager and HR.
        var tooMuch = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "skip_level", reviewerEmploymentId = rig.Peers[0].Employment }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, tooMuch.Status);
        Assert.Contains("propose_only_peers", tooMuch.Body, StringComparison.Ordinal);
        var self = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Subject.Employment }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, self.Status); // nobody is their own peer

        var proposed = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[0].Employment }, Ct);
        Assert.Equal(HttpStatusCode.Created, proposed.Status);
        var assignment = proposed.Json.GetProperty("id").GetGuid();
        Assert.Equal("proposed", await _h.ScalarAsync<string>("select status from hrm.review_assignments where id = $1", Ct, assignment));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[0].Employment }, Ct)).Status);

        // The employee cannot approve their own proposal; a proposal waits and is not answerable.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, $"{P}/assignments/{assignment}/decide", new { approve = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Peers[0].User, $"{P}/assignments/{assignment}/form", Ct)).Status);
        var seen = await _h.GetAsync(rig.Manager.User, $"{P}/participants/{participant}/reviews", Ct);
        Assert.Equal(HttpStatusCode.OK, seen.Status);
        Assert.Equal(1, seen.Json.GetProperty("proposals").GetArrayLength());

        // Another person's manager cannot decide either (outside their scope); the line manager approves, and the peer then has the review in their inbox.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.Peers[1].User, $"{P}/assignments/{assignment}/decide", new { approve = true }, Ct)).Status);
        var approved = await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{assignment}/decide", new { approve = true }, Ct);
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.review_assignments where id = $1", Ct, assignment));
        var inbox = await _h.GetAsync(rig.Peers[0].User, P + "/my-reviews", Ct);
        Assert.Contains(inbox.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("assignmentId").GetGuid() == assignment && i.GetProperty("reviewType").GetString() == "peer");

        // A rejected proposal is cancelled and never answerable.
        var second = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[1].Employment }, Ct);
        var secondId = second.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{secondId}/decide", new { approve = false, reason = "not close enough" }, Ct)).Status);
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.review_assignments where id = $1", Ct, secondId));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Peers[1].User, $"{P}/assignments/{secondId}/form", Ct)).Status);

        // HR may assign directly, but the cycle must ask for the type.
        var threeSixty = await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments", new { reviewType = "360", reviewerEmploymentId = rig.Peers[1].Employment }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, threeSixty.Status);
        Assert.Contains("review_type_not_in_cycle", threeSixty.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ answering

    [Fact]
    public async Task FR_HRM_PRF_04_a_rater_answers_through_their_own_inbox_with_the_sections_of_their_role_and_cannot_change_a_submitted_review()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var self = await rig.AssignmentAsync(participant, "self", rig.Subject);
        var manager = await rig.AssignmentAsync(participant, "manager", rig.Manager);

        // The person reviewed sees their own sections only; the manager sees the manager's.
        var own = await _h.GetAsync(rig.Subject.User, $"{P}/assignments/{self}/form", Ct);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.Contains("self_notes", own.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("c_quality", own.Body, StringComparison.Ordinal);
        var theirs = await _h.GetAsync(rig.Manager.User, $"{P}/assignments/{manager}/form", Ct);
        Assert.Contains("c_quality", theirs.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("self_notes", theirs.Body, StringComparison.Ordinal);

        // Only the rater opens a review: the employee cannot open the manager's, the manager not the employee's, a stranger neither.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Subject.User, $"{P}/assignments/{manager}/form", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Manager.User, $"{P}/assignments/{self}/form", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Peers[0].User, $"{P}/assignments/{manager}/form", Ct)).Status);

        // Mandatory answers are checked on submit; a block of another role is refused.
        var emptySave = await _h.PutAsync(rig.Manager.User, $"{P}/assignments/{manager}/answers", new { answers = new { c_quality = new { rating = 4 } }, rowVersion = theirs.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.OK, emptySave.Status);
        var early = await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{manager}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, early.Status);
        Assert.Contains("c_team", early.Body, StringComparison.Ordinal);
        var wrongRole = await _h.PutAsync(rig.Manager.User, $"{P}/assignments/{manager}/answers", new { answers = new { self_notes = "sneaky" }, rowVersion = emptySave.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongRole.Status);
        var stale = await _h.PutAsync(rig.Manager.User, $"{P}/assignments/{manager}/answers", new { answers = new { c_team = new { rating = 3 } }, rowVersion = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);

        // Submitted reviews move the participant forward and never change again.
        var done = await rig.AnswerAsync(rig.Manager, manager, ReviewRig.ManagerAnswers(4, 5, "Fine"));
        Assert.Equal(HttpStatusCode.OK, done.Status);
        Assert.Equal("manager_review", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{manager}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Manager.User, $"{P}/assignments/{manager}/answers", new { answers = new { c_team = new { rating = 1 } }, rowVersion = 99 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Subject, self, new { self_notes = "Good year" })).Status);
        Assert.Equal("manager_review", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant)); // never back

        // The generic form endpoints do not reach review answers.
        var response = await _h.ScalarAsync<Guid>("select form_response_id from hrm.review_assignments where id = $1", Ct, manager);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Hr, $"/api/hrm/form-responses/{response}/detail", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(rig.Hr, $"/api/hrm/form-responses/{response}/submit", new { }, Ct)).Status);
        var started = await _h.PostAsync(rig.Hr, "/api/hrm/form-responses", new { formId = rig.Form, subjectEmploymentId = rig.Subject.Employment, respondentEmploymentId = rig.Peers[0].Employment, contextType = "review", contextId = manager }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, started.Status);
    }

    [Fact]
    public async Task FR_HRM_PRF_04_a_reviewer_may_decline_a_peer_review_and_a_declined_or_cancelled_review_never_counts()
    {
        var rig = await ReviewRig.CreateAsync(_h, 3, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var declined = await rig.AddPeerAsync(participant, rig.Peers[0]);
        var cancelled = await rig.AddPeerAsync(participant, rig.Peers[1]); // ended with every open request of the kind
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Peers[0].User, $"{P}/assignments/{declined}/decline", new { reason = "I do not know them" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments/stop", new { reviewType = "peer" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Peers[0].User, $"{P}/assignments/{declined}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Peers[1].User, $"{P}/assignments/{cancelled}/form", Ct)).Status);

        // Only one peer answers: with a minimum of two, nothing of the peers is shown, and the declined and cancelled ones do not make up the number.
        var answered = await rig.AddPeerAsync(participant, rig.Peers[2]);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Peers[2], answered, ReviewRig.ManagerAnswers(5, 5, "Great"))).Status);
        var results = await _h.GetAsync(rig.Manager.User, $"{P}/participants/{participant}/results", Ct);
        var peers = results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "peer");
        Assert.True(peers.GetProperty("withheld").GetBoolean());
        Assert.DoesNotContain("Great", results.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ sign-off, outcomes

    [Fact]
    public async Task FR_HRM_PRF_09_sign_off_by_hr_gives_the_final_score_by_the_forms_weights_locks_every_answer_and_raises_the_event_once()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);

        // Nothing to sign before the manager's review is in; the employee never asks for their own sign-off (FR-XM-32).
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
        // The employee sees nothing of the results until the review is signed off.
        var before = await _h.GetAsync(rig.Subject.User, $"{P}/participants/{participant}/results", Ct);
        Assert.Equal(HttpStatusCode.OK, before.Status);
        Assert.False(before.Json.GetProperty("released").GetBoolean());
        Assert.DoesNotContain("c_quality", before.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Subject, await rig.AssignmentAsync(participant, "self", rig.Subject), new { self_notes = "I did well" })).Status);
        var manager = await rig.AssignmentAsync(participant, "manager", rig.Manager);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Manager, manager, ReviewRig.ManagerAnswers(4, 5, "Solid year"))).Status);
        var manages = await _h.GetAsync(rig.Manager.User, $"{P}/participants/{participant}/results", Ct);
        Assert.Equal(4.25m, manages.Json.GetProperty("managerScore").GetDecimal()); // (4 x 3 + 5 x 1) / 4, by hand

        var requested = await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, requested.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1", Ct, participant);
        // Neither the person who asked nor the person reviewed decides it.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Subject.User, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal("manager_review", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);

        Assert.Equal("signed_off", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(4.25m, await _h.ScalarAsync<decimal>("select final_score from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal("4", await _h.ScalarAsync<string>("select final_rating from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses r join hrm.review_assignments a on a.form_response_id = r.id where a.participant_id = $1 and r.status <> 'locked'", Ct, participant));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, ReviewEvents.Completed, participant));
        Assert.DoesNotContain("4.25", await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, ReviewEvents.Completed, participant), StringComparison.Ordinal);

        // A signed-off review keeps its rating for good, even against a direct change (FR-XM-05); a new answer is refused too.
        var change = await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.review_participants set final_score = 5 where id = $1", Ct, participant));
        Assert.Contains("keeps its rating", change.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Boss.Employment }, Ct)).Status);

        // The employee now reads the results, then acknowledges once.
        var after = await _h.GetAsync(rig.Subject.User, $"{P}/participants/{participant}/results", Ct);
        Assert.True(after.Json.GetProperty("released").GetBoolean(), after.Body);
        Assert.Equal(4.25m, after.Json.GetProperty("final").GetProperty("score").GetDecimal());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/acknowledge", new { comment = "Thank you" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/acknowledge", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/acknowledge", new { }, Ct)).Status); // only the person reviewed holds the right
    }

    [Fact]
    public async Task FR_HRM_PRF_09_a_rejected_sign_off_can_be_corrected_and_asked_again()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Manager, await rig.AssignmentAsync(participant, "manager", rig.Manager), ReviewRig.ManagerAnswers(3, 3))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1", Ct, participant);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Approver, $"/api/wf/tasks/{task}/reject", new { comment = "not yet" }, Ct)).Status);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.review_participants where id = $1 and signoff_instance_id is not null", Ct, participant));
        Assert.Equal("manager_review", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PRF_09_outcome_suggestions_come_from_the_customers_bands_with_eligibility_and_the_cycle_without_bands_suggests_nothing()
    {
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        _ = await rig.SignedOffAsync(participant, 4, 5);

        // No bands, no suggestion: nothing is built in.
        var none = await _h.GetAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcomes", Ct);
        Assert.Equal(HttpStatusCode.OK, none.Status);
        var item = none.Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("none", item.GetProperty("suggestion").GetString());
        Assert.False(item.GetProperty("eligible").GetBoolean());

        // Overlapping or unknown bands are refused; valid ones are saved.
        var overlapping = await _h.PutAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcome-rules", new { rules = new object[] { new { minScore = 1, maxScore = 3, suggestion = "none" }, new { minScore = 3, maxScore = 5, suggestion = "increment" } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, overlapping.Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcome-rules", new { rules = new object[] { new { minScore = 1, maxScore = 5, suggestion = "raise" } } }, Ct)).Status);
        var bands = new { rules = new object[] { new { minScore = 1, maxScore = 3.99, suggestion = "none" }, new { minScore = 4, maxScore = 5, suggestion = "increment" } } };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcome-rules", bands, Ct)).Status);
        var withBands = (await _h.GetAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcomes", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("increment", withBands.GetProperty("suggestion").GetString());
        Assert.True(withBands.GetProperty("eligible").GetBoolean());
        Assert.Equal(4.25m, withBands.GetProperty("finalScore").GetDecimal());

        // A person on notice is not eligible; an employee and a manager cannot read the list.
        await _h.ExecAsync("update hrm.employments set status = 'on_notice' where id = $1", Ct, rig.Subject.Employment);
        var notice = (await _h.GetAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcomes", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.False(notice.GetProperty("eligible").GetBoolean());
        Assert.Contains("outcome_not_active", notice.GetProperty("notEligibleReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Subject.User, $"{P}/cycles/{rig.Cycle}/outcomes", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.Manager.User, $"{P}/cycles/{rig.Cycle}/outcomes", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(rig.Manager.User, $"{P}/cycles/{rig.Cycle}/outcome-rules", bands, Ct)).Status);

        // Outcomes are suggestions only: no pay table was written.
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1", Ct, rig.Subject.Employment));
    }

    // ------------------------------------------------------------------ closed cycle and permissions

    [Fact]
    public async Task FR_HRM_PRF_01_closing_the_cycle_stops_answers_and_assignments()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var manager = await rig.AssignmentAsync(participant, "manager", rig.Manager);
        var form = await _h.GetAsync(rig.Manager.User, $"{P}/assignments/{manager}/form", Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/close", new { }, Ct)).Status);
        var late = await _h.PutAsync(rig.Manager.User, $"{P}/assignments/{manager}/answers", new { answers = new { c_quality = new { rating = 4 } }, rowVersion = form.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[0].Employment }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/outcome-rules", new { rules = Array.Empty<object>() }, Ct)).Status);
    }

    [Fact]
    public async Task GHR_09_who_may_manage_and_read_reviews_follows_the_role_and_the_data_scope()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var stranger = rig.Peers[0];

        // A stranger sees neither the review panel nor the results of someone else; a manager sees their team's, not another team's.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger.User, $"{P}/participants/{participant}/reviews", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger.User, $"{P}/participants/{participant}/results", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(rig.Manager.User, $"{P}/participants/{participant}/results", Ct)).Status);
        var bossParticipant = await rig.ParticipantOfAsync(rig.Boss);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(rig.Manager.User, $"{P}/participants/{bossParticipant}/results", Ct)).Status);

        // Only HR generates assignments; an employee cannot assign for someone else.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Manager.User, $"{P}/cycles/{rig.Cycle}/assignments/generate", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(stranger.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = stranger.Employment }, Ct)).Status);

        // The team view lists each person in scope: the employee sees only themself.
        var team = await _h.GetAsync(rig.Subject.User, $"{P}/cycles/{rig.Cycle}/reviews", Ct);
        Assert.Equal(1, team.Json.GetProperty("items").GetArrayLength());
        var all = await _h.GetAsync(rig.Hr, $"{P}/cycles/{rig.Cycle}/reviews", Ct);
        Assert.Equal(3, all.Json.GetProperty("items").GetArrayLength());
    }
}
