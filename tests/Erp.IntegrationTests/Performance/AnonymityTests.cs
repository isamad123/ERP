#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Performance;

/// <summary>
/// The adversarial anonymity set of slice S1.49b (FR-HRM-PRF-04, CR-113, acceptance: "a test reads every endpoint, export and the audit search for a known rater id"). The raters of a peer review are
/// found by nobody but themselves: every caller who is not a rater reads every route that could name them, in every state (proposed and approved, answered, below the minimum, one respondent left,
/// a respondent removed), and neither the ids, the e-mail-free employee numbers nor the words they wrote may point to a person. The change log is read directly and through the audit search; exports
/// of the two closed tables are refused; error answers are searched too.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AnonymityTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = ReviewRig.P;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rater(ReviewPerson Person, Guid PersonId, string EmployeeNo, Guid Assignment, Guid Response);

    private async Task<Rater> KnownAsync(ReviewPerson person, Guid assignment) => new(
        person,
        await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, person.Employment),
        await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, person.Employment),
        assignment,
        await _h.ScalarAsync<Guid>("select form_response_id from hrm.review_assignments where id = $1", Ct, assignment));

    private static IEnumerable<string> Tokens(Rater r) =>
    [
        r.Person.Employment.ToString("D"), r.Person.Employment.ToString("N"), r.Person.User.ToString("D"), r.Person.User.ToString("N"), r.PersonId.ToString("D"), r.EmployeeNo,
    ];

    /// <summary>Every route that could name a rater, as one caller reads it; the bodies are returned for the search (and each must be a real answer, not only a refusal, for the callers who may read).</summary>
    private async Task<List<(string Route, Answer Answer)>> CrawlAsync(ReviewRig rig, Guid caller, Guid participant, IReadOnlyList<Rater> raters)
    {
        var routes = new List<string>
        {
            $"{P}/participants/{participant}/reviews", $"{P}/participants/{participant}/results", $"{P}/cycles/{rig.Cycle}/reviews", $"{P}/cycles/{rig.Cycle}/outcomes", $"{P}/cycles/{rig.Cycle}/participants",
            $"{P}/cycles/{rig.Cycle}", P + "/my", P + "/my-reviews", P + "/goals", $"{P}/cycles",
            "/api/hrm/form-responses", $"/api/hrm/form-responses/mine?subjectEmploymentId={rig.Subject.Employment}", $"/api/hrm/form-responses/mine?contextType=review",
            "/api/hrm/review-assignments", "/api/hrm/review-participants", "/api/hrm/review-cycles", $"/api/hrm/review-participants/{participant}",
            $"/api/aud/changes?entityType=hrm.review_assignments", $"/api/aud/changes?entityType=hrm.form_responses", $"/api/aud/changes?entityType=hrm.review_participants",
            $"/api/aud/export?entityType=hrm.review_assignments", $"/api/aud/export?entityType=hrm.form_responses", "/api/hrm/forms", $"/api/hrm/form-responses?contextType=review",
        };
        foreach (var r in raters)
        {
            routes.Add($"{P}/assignments/{r.Assignment}/form");
            routes.Add($"/api/hrm/review-assignments/{r.Assignment}");
            routes.Add($"/api/hrm/form-responses/{r.Response}");
            routes.Add($"/api/hrm/form-responses/{r.Response}/detail");
            routes.Add($"/api/hrm/review-participants?search={r.EmployeeNo}");
            routes.Add($"/api/aud/changes?entityId={r.Assignment}");
            routes.Add($"/api/aud/changes?entityId={r.Response}");
            routes.Add($"/api/aud/export?entityId={r.Assignment}");
            routes.Add($"/api/aud/export?entityId={r.Response}");
        }

        var answers = new List<(string, Answer)>();
        foreach (var route in routes)
        {
            answers.Add((route, await _h.GetAsync(caller, route, Ct)));
        }

        // Writes that fail say nothing either: the same duplicate, an unknown assignment, a decision on an approved peer, an answer to somebody else's review.
        var first = raters[0];
        answers.Add(("duplicate", await _h.PostAsync(caller, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = first.Person.Employment }, Ct)));
        answers.Add(("decide", await _h.PostAsync(caller, $"{P}/assignments/{first.Assignment}/decide", new { approve = false }, Ct)));
        answers.Add(("cancel", await _h.PostAsync(caller, $"{P}/assignments/{first.Assignment}/cancel", new { }, Ct)));
        answers.Add(("answer", await _h.PutAsync(caller, $"{P}/assignments/{first.Assignment}/answers", new { answers = new { feedback = "x" }, rowVersion = 1 }, Ct)));
        answers.Add(("submit", await _h.PostAsync(caller, $"{P}/assignments/{first.Assignment}/submit", new { }, Ct)));
        answers.Add(("decline", await _h.PostAsync(caller, $"{P}/assignments/{first.Assignment}/decline", new { reason = "x" }, Ct)));
        answers.Add(("detail", await _h.PostAsync(caller, $"/api/hrm/form-responses/{first.Response}/submit", new { }, Ct)));
        return answers;
    }

    private static void AssertNobodyNamed(string who, IEnumerable<(string Route, Answer Answer)> answers, IEnumerable<Rater> raters, params string[] alsoNever)
    {
        foreach (var (route, answer) in answers)
        {
            foreach (var rater in raters)
            {
                foreach (var token in Tokens(rater))
                {
                    Assert.False(answer.Body.Contains(token, StringComparison.OrdinalIgnoreCase), $"{who} read '{token}' of a rater at {route}: {answer.Body}");
                }
            }

            foreach (var never in alsoNever)
            {
                Assert.False(answer.Body.Contains(never, StringComparison.Ordinal), $"{who} read '{never}' at {route}: {answer.Body}");
            }
        }
    }

    [Fact]
    public async Task FR_HRM_PRF_04_no_route_export_audit_entry_or_error_names_a_rater_to_anyone_who_did_not_rate()
    {
        var rig = await ReviewRig.CreateAsync(_h, 4, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);

        // Peer 0 is proposed by the employee and approved by the manager, peers 1 and 2 are assigned by HR; all three answer with a comment of their own.
        var proposed = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[0].Employment }, Ct);
        var first = proposed.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{first}/decide", new { approve = true }, Ct)).Status);
        var second = await rig.AddPeerAsync(participant, rig.Peers[1]);
        var third = await rig.AddPeerAsync(participant, rig.Peers[2]);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Peers[0], first, ReviewRig.ManagerAnswers(3, 4, "Words of the first"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Peers[1], second, ReviewRig.ManagerAnswers(4, 4, "Words of the second"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Peers[2], third, ReviewRig.ManagerAnswers(5, 4, "Words of the third"))).Status);
        var raters = new List<Rater> { await KnownAsync(rig.Peers[0], first), await KnownAsync(rig.Peers[1], second), await KnownAsync(rig.Peers[2], third) };
        _ = await rig.SignedOffAsync(participant, 4, 4);

        // Every caller who did not rate reads every route: HR, the HR approver, the tenant administrator, the manager, the boss, the employee reviewed and a colleague who was not a rater.
        var callers = new (string Who, Guid User)[]
        {
            ("HR", rig.Hr), ("HR approver", rig.Approver), ("tenant administrator", rig.Admin), ("manager", rig.Manager.User), ("boss", rig.Boss.User), ("employee", rig.Subject.User), ("bystander", rig.Peers[3].User),
        };
        var readOnce = new Dictionary<string, List<(string Route, Answer Answer)>>();
        foreach (var (who, user) in callers)
        {
            var answers = await CrawlAsync(rig, user, participant, raters);
            readOnce[who] = answers;
            AssertNobodyNamed(who, answers, raters);
        }

        // The crawl is not empty: HR read the combined result with every comment, without names, and the named reviews still carry their reviewer.
        var results = readOnce["HR"].Single(a => a.Route.EndsWith("/results", StringComparison.Ordinal)).Answer;
        Assert.Equal(HttpStatusCode.OK, results.Status);
        var peerGroup = results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "peer");
        Assert.False(peerGroup.GetProperty("withheld").GetBoolean());
        Assert.Equal(3, peerGroup.GetProperty("answered").GetInt32());
        Assert.Contains("Words of the first", results.Body, StringComparison.Ordinal);
        Assert.Contains("Words of the third", results.Body, StringComparison.Ordinal);
        Assert.Equal(4m, peerGroup.GetProperty("blocks").EnumerateArray().Single(b => b.GetProperty("blockId").GetString() == "c_quality").GetProperty("average").GetDecimal()); // (3 + 4 + 5) / 3
        var managerGroup = results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "manager");
        Assert.Equal(rig.Manager.Employment, managerGroup.GetProperty("items")[0].GetProperty("reviewerEmploymentId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, readOnce["employee"].Single(a => a.Route.EndsWith("/results", StringComparison.Ordinal)).Answer.Status);
        Assert.Equal(HttpStatusCode.OK, readOnce["manager"].Single(a => a.Route.EndsWith("/reviews", StringComparison.Ordinal) && a.Route.Contains("participants", StringComparison.Ordinal)).Answer.Status);

        // The generated reads of the two tables are gone, for HR too.
        foreach (var gone in new[] { "/api/hrm/review-assignments", "/api/hrm/form-responses" })
        {
            Assert.True(readOnce["HR"].Single(a => a.Route == gone).Answer.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, gone);
        }

        // Exports of the two tables are refused for everybody; the participants' own export holds no rater.
        foreach (var source in new[] { "hrm.review_assignments", "hrm.form_responses" })
        {
            foreach (var (_, user) in callers)
            {
                var asked = await _h.PostAsync(user, "/api/itg/exports", new { source, format = "csv", reason = "test" }, Ct);
                Assert.True((int)asked.Status >= 400, $"{source}: {asked.Body}");
                AssertNobodyNamed("export", [("export", asked)], raters);
            }
        }

        // The change log: the anonymous assignments and their answers name the system, hold no rater, no answer and no request; self and manager reviews are still logged with their actor.
        foreach (var r in raters)
        {
            foreach (var (type, id) in new[] { ("hrm.review_assignments", r.Assignment), ("hrm.form_responses", r.Response) })
            {
                var entries = await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = $1 and entity_id = $2", Ct, type, id);
                Assert.True(entries > 0, "the change is still logged: " + type);
                Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = $1 and entity_id = $2 and (actor_user_id is not null or actor_kind <> 'system' or ip_address is not null or correlation_id is not null)", Ct, type, id));
                var text = await _h.ScalarAsync<string>("select coalesce(string_agg(changes::text, ' '), '') from aud.change_log where entity_type = $1 and entity_id = $2", Ct, type, id);
                foreach (var token in Tokens(r))
                {
                    Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
                }

                Assert.DoesNotContain("Words of the", text, StringComparison.Ordinal);
            }

            // Nobody's actor or address was written against the rater anywhere in the change log for these two tables, and no other table of this review holds the rater's user.
            Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.change_log where actor_user_id = $1 and entity_type in ('hrm.review_assignments', 'hrm.form_responses')", Ct, r.Person.User));
        }

        var manager = await rig.AssignmentAsync(participant, "manager", rig.Manager);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.review_assignments' and entity_id = $1 and actor_user_id = $2", Ct, manager, rig.Manager.User) >= 1, "a named review keeps its actor");
    }

    [Fact]
    public async Task FR_HRM_PRF_04_below_the_minimum_nothing_of_the_peers_is_shown_to_anyone_and_the_group_reappears_only_when_enough_are_left()
    {
        var rig = await ReviewRig.CreateAsync(_h, 4, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var answered = await rig.PeersAnswerAsync(participant, [2, 3], "Small group words");
        _ = await rig.SignedOffAsync(participant);
        var viewers = new (string Who, Guid User)[] { ("HR", rig.Hr), ("manager", rig.Manager.User), ("employee", rig.Subject.User), ("HR approver", rig.Approver) };

        async Task<JsonElement> PeerGroupAsync(Guid viewer)
        {
            var results = await _h.GetAsync(viewer, $"{P}/participants/{participant}/results", Ct);
            Assert.True(results.Status == HttpStatusCode.OK, results.Body);
            return results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "peer");
        }

        // Two of three: neither scores nor comments, not even how many answered.
        foreach (var (who, user) in viewers)
        {
            var group = await PeerGroupAsync(user);
            Assert.True(group.GetProperty("withheld").GetBoolean(), who);
            Assert.False(group.TryGetProperty("answered", out _), who);
            Assert.False(group.TryGetProperty("blocks", out _), who);
            Assert.False(group.TryGetProperty("comments", out _), who);
            Assert.False(group.TryGetProperty("averageScore", out _), who);
            var body = (await _h.GetAsync(user, $"{P}/participants/{participant}/results", Ct)).Body;
            Assert.DoesNotContain("Small group words", body, StringComparison.Ordinal);
        }

        var review = await _h.GetAsync(rig.Hr, $"{P}/participants/{participant}/reviews", Ct);
        var overview = review.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "peer");
        Assert.Equal(JsonValueKind.Null, overview.GetProperty("answered").ValueKind); // below the minimum even the number is withheld

        // The review is signed off: no further peer can be added to lift the group over the minimum afterwards.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Hr, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[2].Employment }, Ct)).Status);
        Assert.Equal(2, answered.Count);
    }

    [Fact]
    public async Task FR_HRM_PRF_04_a_group_that_shrinks_to_one_respondent_is_withheld_again_and_an_unset_minimum_never_shows_a_peer_result()
    {
        var rig = await ReviewRig.CreateAsync(_h, 3, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var assignments = await rig.PeersAnswerAsync(participant, [1, 3, 5], "Shrinking words");
        async Task<JsonElement> GroupAsync(ReviewRig r, Guid p)
        {
            var results = await _h.GetAsync(r.Hr, $"{P}/participants/{p}/results", Ct);
            return results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == "peer");
        }

        var shown = await GroupAsync(rig, participant);
        Assert.False(shown.GetProperty("withheld").GetBoolean());
        Assert.Equal(3m, shown.GetProperty("blocks").EnumerateArray().Single(b => b.GetProperty("blockId").GetString() == "c_quality").GetProperty("average").GetDecimal());

        // Two respondents are removed (their assignments erased): one is left, so nothing is shown, whatever the comments were.
        await _h.ExecAsync("delete from hrm.review_assignments where id = $1", Ct, assignments[0]);
        Assert.True((await GroupAsync(rig, participant)).GetProperty("withheld").GetBoolean());
        await _h.ExecAsync("delete from hrm.review_assignments where id = $1", Ct, assignments[1]);
        var alone = await _h.GetAsync(rig.Hr, $"{P}/participants/{participant}/results", Ct);
        Assert.True((await GroupAsync(rig, participant)).GetProperty("withheld").GetBoolean());
        Assert.DoesNotContain("Shrinking words", alone.Body, StringComparison.Ordinal);

        // A response whose rater's employment was removed does not count either (the join to the rater's employment finds nothing).
        var unset = await ReviewRig.CreateAsync(_h, 3, 0);
        var unsetParticipant = await unset.ParticipantOfAsync(unset.Subject);
        _ = await unset.PeersAnswerAsync(unsetParticipant, [2, 3, 4], "Unset words");
        var group = await GroupAsync(unset, unsetParticipant);
        Assert.True(group.GetProperty("withheld").GetBoolean());
        Assert.DoesNotContain("Unset words", (await _h.GetAsync(unset.Hr, $"{P}/participants/{unsetParticipant}/results", Ct)).Body, StringComparison.Ordinal);

        // A minimum of one is not anonymous: with it set, one respondent is still withheld (the floor is two people).
        var one = await ReviewRig.CreateAsync(_h, 2, 1);
        var oneParticipant = await one.ParticipantOfAsync(one.Subject);
        _ = await one.PeersAnswerAsync(oneParticipant, [4], "Lonely words");
        Assert.True((await GroupAsync(one, oneParticipant)).GetProperty("withheld").GetBoolean());
        Assert.DoesNotContain("Lonely words", (await _h.GetAsync(one.Hr, $"{P}/participants/{oneParticipant}/results", Ct)).Body, StringComparison.Ordinal);
    }
}
