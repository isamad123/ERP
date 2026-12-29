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
