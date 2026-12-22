using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// Slice S1.71a Build item 4 (FR-HRM-MUX-11; finding 6): the phone's global search finds only what the signed-in person can read in the module's own lists, matches by the start of a
/// number or word, and needs two characters.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MeSearchTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "srch");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    [Trait("Requirement", "FR-HRM-MUX-11")]
    public async Task FR_HRM_MUX_11_search_finds_the_persons_own_requests_and_nothing_of_a_colleague()
    {
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, first) = await org.HireAsync("employee");
        var (_, second) = await org.HireAsync("employee");
        var kinds = await _h.GetAsync(first, "/api/hrm/me/service-kinds", Ct);
        var kind = kinds.Json.GetProperty("items").EnumerateArray().First(k => !k.GetProperty("isLetter").GetBoolean()).GetProperty("code").GetString();
        var made = await _h.PostAsync(first, "/api/hrm/me/service-requests", new { kind, note = "secret words" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var number = made.Json.GetProperty("requestNo").GetString()!;

        var mine = await _h.GetAsync(first, $"/api/hrm/me/search?q={Uri.EscapeDataString(number)}", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Contains(mine.Json.GetProperty("groups").EnumerateArray(), g => g.GetProperty("kind").GetString() == "requests");
        Assert.DoesNotContain("secret words", mine.Body, StringComparison.Ordinal); // a hit is a line, never the text

        var theirs = await _h.GetAsync(second, $"/api/hrm/me/search?q={Uri.EscapeDataString(number)}", Ct);
        Assert.Equal(HttpStatusCode.OK, theirs.Status);
        Assert.DoesNotContain(made.Json.GetProperty("id").GetString()!, theirs.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(first, "/api/hrm/me/search?q=a", Ct)).Status);
    }
}
