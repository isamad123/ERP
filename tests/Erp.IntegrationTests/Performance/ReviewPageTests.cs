using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Performance;

/// <summary>
/// What the pages of a review rely on (slice G33; lines A40, B157 and B158), with the shipped roles: before the sign-off the manager and HR read the named answers and the combined ones, the person reviewed
/// reads nothing, and nobody reads the peers below the smallest number; an employee finds a colleague to propose; the round says that no smallest number is set. The answers the web tests are fed with
/// are compared here with the server's (<see cref="WebAnswers"/>).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReviewPageTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = ReviewRig.P;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Answer> ResultsAsync(Guid user, Guid participant)
    {
        var answer = await _h.GetAsync(user, $"{P}/participants/{participant}/results", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer;
    }

    private static JsonElement Group(Answer results, string type) => results.Json.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("reviewType").GetString() == type);

    [Fact]
    public async Task G33_FR_HRM_PRF_04_PRF_09_before_the_sign_off_manager_and_HR_read_what_the_anonymity_rule_allows_and_the_person_reviewed_reads_nothing()
    {
        var rig = await ReviewRig.CreateAsync(_h, 4, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Subject, await rig.AssignmentAsync(participant, "self", rig.Subject), new { self_notes = "My own words" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Manager, await rig.AssignmentAsync(participant, "manager", rig.Manager), ReviewRig.ManagerAnswers(4, 5, "Words of the manager"))).Status);
        _ = await rig.PeersAnswerAsync(participant, [2, 3], "Words of a peer");

        // Two of three peers: the named answers are there, of the peers nothing. The approver holds the shipped role of HR, the manager that of a line manager.
        foreach (var (who, user) in new[] { ("manager", rig.Manager.User), ("HR", rig.Approver) })
        {
            var results = await ResultsAsync(user, participant);
            Assert.False(results.Json.GetProperty("released").GetBoolean(), who);
            Assert.Equal(JsonValueKind.Null, results.Json.GetProperty("final").ValueKind);
            Assert.Equal(4.25m, results.Json.GetProperty("managerScore").GetDecimal()); // (4 x 3 + 5 x 1) / 4
            Assert.Contains("My own words", results.Body, StringComparison.Ordinal);
            Assert.Contains("Words of the manager", results.Body, StringComparison.Ordinal);
            Assert.True(Group(results, "peer").GetProperty("withheld").GetBoolean(), who);
            Assert.DoesNotContain("Words of a peer", results.Body, StringComparison.Ordinal);
        }

        await SubjectReadsNothingAsync();

        // The third peer: combined numbers and comments, and nobody named.
        var third = await rig.AddPeerAsync(participant, rig.Peers[2]);
        Assert.Equal(HttpStatusCode.OK, (await rig.AnswerAsync(rig.Peers[2], third, ReviewRig.ManagerAnswers(4, 3, "Words of a peer 3"))).Status);
        foreach (var (who, user) in new[] { ("manager", rig.Manager.User), ("HR", rig.Approver) })
        {
            var results = await ResultsAsync(user, participant);
            var peers = Group(results, "peer");
            Assert.False(peers.GetProperty("withheld").GetBoolean(), who);
            Assert.Equal(3, peers.GetProperty("answered").GetInt32());
            Assert.Equal(3m, peers.GetProperty("averageScore").GetDecimal()); // 2.25, 3 and 3.75
            foreach (var peer in rig.Peers)
            {
                Assert.DoesNotContain(peer.Employment.ToString(), results.Body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(peer.User.ToString(), results.Body, StringComparison.OrdinalIgnoreCase);
            }

            WebAnswers.Same("review-before-signoff", results.Json, "released", "status", "reviewType", "anonymous", "withheld", "kind");
        }

        await SubjectReadsNothingAsync();

        // Asked for: the approver reads the same in the approval, and the page knows that it waits.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct)).Status);
        var asked = await ResultsAsync(rig.Approver, participant);
        Assert.True(asked.Json.GetProperty("signoff").GetProperty("waiting").GetBoolean());
        Assert.Contains("Words of the manager", asked.Body, StringComparison.Ordinal);
        await SubjectReadsNothingAsync();

        async Task SubjectReadsNothingAsync()
        {
            var own = await ResultsAsync(rig.Subject.User, participant);
            Assert.False(own.Json.TryGetProperty("groups", out _));
            Assert.False(own.Json.TryGetProperty("managerScore", out _));
            Assert.DoesNotContain("Words of", own.Body, StringComparison.Ordinal);
            WebAnswers.Same("review-own-before-signoff", own.Json, "released", "status");
        }
    }

    [Fact]
    public async Task R3571_FR_HRM_PRF_04_the_combined_result_opens_once_when_nobody_of_the_kind_is_still_asked()
    {
        var rig = await ReviewRig.CreateAsync(_h, 5, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var silent = await rig.AddPeerAsync(participant, rig.Peers[3]);
        var proposed = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[4].Employment }, Ct);
        Assert.Equal(HttpStatusCode.Created, proposed.Status);
        _ = await rig.PeersAnswerAsync(participant, [2, 3, 4], "Words of a peer");

        // Three have answered and the smallest number is two, but one is still asked and one proposal waits: nothing, and no number that tells how many it is about.
        await ClosedAsync(invited: 4);
        WebAnswers.Same("review-waiting", Group(await ResultsAsync(rig.Manager.User, participant), "peer"), "reviewType", "anonymous", "withheld", "waiting");
        WebAnswers.Same("review-waiting-reviewers", await ReviewersAsync(rig.Manager.User), "reviewType", "anonymous", "waiting");

        // The proposal is turned down: the silent one is still asked. Once they decline, the whole result opens at once.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"{P}/assignments/{proposed.Json.GetProperty("id").GetGuid()}/decide", new { approve = false, reason = "No" }, Ct)).Status);
        await ClosedAsync(invited: 4);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Peers[3].User, $"{P}/assignments/{silent}/decline", new { reason = "No time" }, Ct)).Status);
        foreach (var user in new[] { rig.Manager.User, rig.Approver })
        {
            var peers = Group(await ResultsAsync(user, participant), "peer");
            Assert.False(peers.GetProperty("withheld").GetBoolean());
            Assert.Equal((3, 4), (peers.GetProperty("answered").GetInt32(), peers.GetProperty("invited").GetInt32()));
            Assert.Equal(3, (await ReviewersAsync(user)).GetProperty("answered").GetInt32());
        }

        async Task ClosedAsync(int invited)
        {
            foreach (var user in new[] { rig.Manager.User, rig.Approver })
            {
                var results = await ResultsAsync(user, participant);
                var peers = Group(results, "peer");
                Assert.True(peers.GetProperty("withheld").GetBoolean());
                Assert.True(peers.GetProperty("waiting").GetBoolean());
                Assert.Equal(["anonymous", "invited", "minRespondents", "reviewType", "waiting", "withheld"], peers.EnumerateObject().Select(o => o.Name).Order(StringComparer.Ordinal));
                Assert.Equal(invited, peers.GetProperty("invited").GetInt32());
                Assert.DoesNotContain("Words of a peer", results.Body, StringComparison.Ordinal);
                var reviewers = await ReviewersAsync(user);
                Assert.Equal(JsonValueKind.Null, reviewers.GetProperty("answered").ValueKind);
                Assert.True(reviewers.GetProperty("waiting").GetBoolean());
            }
        }

        async Task<JsonElement> ReviewersAsync(Guid user) => Group(await _h.GetAsync(user, $"{P}/participants/{participant}/reviews", Ct), "peer");
    }

    [Fact]
    public async Task R3571_FR_HRM_PRF_04_PRF_09_the_sign_off_opens_nothing_while_somebody_is_asked_and_asking_nobody_more_does_without_naming_or_counting()
    {
        var rig = await ReviewRig.CreateAsync(_h, 3, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        _ = await rig.AddPeerAsync(participant, rig.Peers[2]);
        _ = await rig.PeersAnswerAsync(participant, [2, 3], "Words of a peer");
        _ = await rig.SignedOffAsync(participant);
        foreach (var user in new[] { rig.Manager.User, rig.Approver, rig.Subject.User })
        {
            var results = await ResultsAsync(user, participant);
            Assert.True(results.Json.GetProperty("released").GetBoolean());
            Assert.True(Group(results, "peer").GetProperty("waiting").GetBoolean());
            Assert.DoesNotContain("Words of a peer", results.Body, StringComparison.Ordinal);
        }

        // Only who manages the reviews of the person: never the person themself, nobody without the right, and only an anonymous kind.
        var stop = $"{P}/participants/{participant}/assignments/stop";
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Subject.User, stop, new { reviewType = "peer" }, Ct)).Status);
        Assert.True((await _h.PostAsync(rig.Peers[0].User, stop, new { reviewType = "peer" }, Ct)).Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Manager.User, stop, new { reviewType = "manager" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(rig.Manager.User, stop, new { }, Ct)).Status);
        Assert.True(Group(await ResultsAsync(rig.Manager.User, participant), "peer").GetProperty("waiting").GetBoolean());

        // The answer is the same whether something was open or not, and names nobody.
        var first = await _h.PostAsync(rig.Manager.User, stop, new { reviewType = "peer" }, Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        Assert.Equal(first.Body, (await _h.PostAsync(rig.Manager.User, stop, new { reviewType = "peer" }, Ct)).Body);
        Assert.Equal(["participantId", "reviewType"], first.Json.EnumerateObject().Select(o => o.Name).Order(StringComparer.Ordinal));
        foreach (var user in new[] { rig.Manager.User, rig.Approver, rig.Subject.User })
        {
            var peers = Group(await ResultsAsync(user, participant), "peer");
            Assert.False(peers.GetProperty("withheld").GetBoolean());
            Assert.Equal(2, peers.GetProperty("answered").GetInt32());
        }
    }

    [Fact]
    public async Task R3571_FR_HRM_PRF_04_below_the_smallest_number_asking_nobody_more_shows_neither_the_answers_nor_a_number_that_tells_how_many_there_are()
    {
        var rig = await ReviewRig.CreateAsync(_h, 3, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        _ = await rig.PeersAnswerAsync(participant, [4], "Words of a peer");
        _ = await rig.AddPeerAsync(participant, rig.Peers[1]);
        _ = await rig.AddPeerAsync(participant, rig.Peers[2]);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager.User, $"{P}/participants/{participant}/assignments/stop", new { reviewType = "peer" }, Ct)).Status);
        var results = await ResultsAsync(rig.Manager.User, participant);
        var peers = Group(results, "peer");
        Assert.True(peers.GetProperty("withheld").GetBoolean());
        Assert.False(peers.GetProperty("waiting").GetBoolean());
        Assert.Equal(JsonValueKind.Null, peers.GetProperty("invited").ValueKind);
        Assert.DoesNotContain("Words of a peer", results.Body, StringComparison.Ordinal);
        var reviewers = Group(await _h.GetAsync(rig.Manager.User, $"{P}/participants/{participant}/reviews", Ct), "peer");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (reviewers.GetProperty("invited").ValueKind, reviewers.GetProperty("answered").ValueKind));
        var team = await _h.GetAsync(rig.Manager.User, $"{P}/cycles/{rig.Cycle}/reviews", Ct);
        Assert.Equal(JsonValueKind.Null, team.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("participantId").GetGuid() == participant).GetProperty("peersInvited").ValueKind);
    }

    [Fact]
    public async Task R3557_FR_HRM_PRF_04_once_the_combined_result_is_shown_nobody_else_is_asked_or_proposed_for_that_kind()
    {
        var rig = await ReviewRig.CreateAsync(_h, 4, 2);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var address = $"{P}/participants/{participant}/assignments";
        _ = await rig.PeersAnswerAsync(participant, [4], "Words of a peer");

        // One answer, nobody asked any more, nothing shown: a further peer may still be asked, else the result would never be reached.
        Assert.True(await MayProposeAsync());
        _ = await rig.AnswerAsync(rig.Peers[1], await rig.AddPeerAsync(participant, rig.Peers[1]), ReviewRig.ManagerAnswers(2, 3, "Words of a peer 2"));
        var before = Group(await ResultsAsync(rig.Manager.User, participant), "peer").GetRawText();
        Assert.Contains("\"withheld\":false", before, StringComparison.Ordinal);

        // Shown: the manager, HR and the person reviewed are refused with the same words, for somebody new as for somebody who was asked before.
        foreach (var user in new[] { rig.Manager.User, rig.Hr, rig.Subject.User })
        {
            foreach (var peer in new[] { rig.Peers[2], rig.Peers[0] })
            {
                var refused = await _h.PostAsync(user, address, new { reviewType = "peer", reviewerEmploymentId = peer.Employment }, Ct);
                Assert.Equal(HttpStatusCode.Conflict, refused.Status);
                Assert.Contains("errors.hrm.performance.group_complete", refused.Body, StringComparison.Ordinal);
            }
        }

        Assert.False(await MayProposeAsync());
        Assert.Equal(before, Group(await ResultsAsync(rig.Manager.User, participant), "peer").GetRawText());

        // A named kind is not concerned.
        var named = await _h.PostAsync(rig.Hr, address, new { reviewType = "skip_level", reviewerEmploymentId = rig.Peers[3].Employment }, Ct);
        Assert.True(named.Status == HttpStatusCode.Created, named.Body);

        async Task<bool> MayProposeAsync() => (await _h.GetAsync(rig.Subject.User, $"{P}/participants/{participant}/reviews", Ct)).Json.GetProperty("canPropose").GetBoolean();
    }

    [Fact]
    public async Task G33_FR_HRM_PRF_04_an_employee_finds_a_colleague_in_the_staff_directory_and_proposes_them()
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, 3);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        var name = await _h.ScalarAsync<string>("select p.first_name from hrm.employments e join hrm.persons p on p.id = e.person_id where e.id = $1", Ct, rig.Peers[0].Employment);

        // The list of employments holds the own record only, so it cannot be the place to look a colleague up.
        var list = await _h.GetAsync(rig.Subject.User, $"/api/hrm/employments?companyId={rig.Company}&limit=200", Ct);
        Assert.Equal([rig.Subject.Employment], list.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()));

        var directory = await _h.GetAsync(rig.Subject.User, "/api/hrm/directory?limit=15", Ct);
        Assert.True(directory.Json.GetProperty("enabled").GetBoolean(), directory.Body);
        var found = await _h.GetAsync(rig.Subject.User, $"/api/hrm/directory?search={Uri.EscapeDataString(name)}&limit=15", Ct);
        WebAnswers.Same("directory-colleague", found.Json, "enabled", "more");
        Assert.Contains(found.Json.GetProperty("people").EnumerateArray(), p => p.GetProperty("employmentId").GetGuid() == rig.Peers[0].Employment);
        var proposed = await _h.PostAsync(rig.Subject.User, $"{P}/participants/{participant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rig.Peers[0].Employment }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.Created, proposed.Body);
        Assert.Equal("proposed", proposed.Json.GetProperty("status").GetString());

        // Switched off, the page is told so and says who names the peers.
        var off = await _h.PutAsync(rig.Admin, "/api/cfg/settings/hrm.directory.staff_enabled", new { layer = "company", scopeId = rig.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.False((await _h.GetAsync(rig.Subject.User, "/api/hrm/directory?limit=15", Ct)).Json.GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)] // never fewer than two, whatever the setting (R-392), and the page says so
    [InlineData(4, 4)]
    public async Task G33_FR_HRM_PRF_04_the_round_and_the_results_say_the_smallest_number_that_is_held_to(int setting, int said)
    {
        var rig = await ReviewRig.CreateAsync(_h, 1, setting);
        Assert.Equal(said, (await _h.GetAsync(rig.Approver, $"{P}/cycles/{rig.Cycle}", Ct)).Json.GetProperty("minRespondents").GetInt32());
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        Assert.Equal(said, Group(await ResultsAsync(rig.Manager.User, participant), "peer").GetProperty("minRespondents").GetInt32());
    }
}
