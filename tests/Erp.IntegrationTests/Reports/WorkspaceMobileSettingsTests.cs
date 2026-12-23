using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// What the phone app asks the server about the role workspaces (slice S1.69d; FR-HRM-MUX-02, SSP-10, WSP-32; R-1575): each workspace's phone switch (<c>hrm.ssp.workspace.&lt;code&gt;.mobile</c>, on by default,
/// the company's to switch off) and the hours the phone may keep the last dashboard (<c>hrm.mobile.workspace_cache_hours</c>, answered with the dashboard so the phone needs no second call).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WorkspaceMobileSettingsTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S169d_FR_HRM_MUX_02_every_role_workspace_is_available_for_phones_until_the_company_switches_it_off()
    {
        var user = await _h.UserAsync(Ct, null, "line_manager");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var before = await _h.GetAsync(user, "/api/hrm/me/functions", Ct);
        Assert.Equal(HttpStatusCode.OK, before.Status);
        var codes = before.Json.GetProperty("workspaces").EnumerateArray().ToDictionary(w => w.GetProperty("code").GetString()!, w => w.GetProperty("mobile").GetBoolean());
        Assert.Equal(["executive", "hr", "manager"], codes.Keys.Order(StringComparer.Ordinal));
        Assert.All(codes.Values, on => Assert.True(on));

        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.ssp.workspace.hr.mobile", new { layer = "tenant", value = false, reason = "test" }, Ct);
        Assert.True(off.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, off.Body);
        var after = (await _h.GetAsync(user, "/api/hrm/me/functions", Ct)).Json.GetProperty("workspaces").EnumerateArray().ToDictionary(w => w.GetProperty("code").GetString()!, w => w.GetProperty("mobile").GetBoolean());
        Assert.False(after["hr"]);
        Assert.True(after["manager"] && after["executive"]);
    }

    [Fact]
    public async Task S169d_FR_HRM_WSP_32_the_dashboard_says_how_many_hours_the_phone_may_keep_its_cacheable_tiles()
    {
        var executive = await _h.UserAsync(Ct, null, "executive");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var answer = await _h.GetAsync(executive, "/api/hrm/executive/dashboard?codes=headcount", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal(72, answer.Json.GetProperty("mobile").GetProperty("cacheHours").GetInt32());

        var none = await _h.PutAsync(admin, "/api/cfg/settings/hrm.mobile.workspace_cache_hours", new { layer = "tenant", value = 0, reason = "test" }, Ct);
        Assert.True(none.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, none.Body);
        Assert.Equal(0, (await _h.GetAsync(executive, "/api/hrm/executive/dashboard?codes=headcount", Ct)).Json.GetProperty("mobile").GetProperty("cacheHours").GetInt32());
    }
}
