using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Fleet;

/// <summary>
/// Slice S1.63a Build item 5 (FR-ADM-OPS-09, R-679): the customer's version page shows each installed module's version against the version this release ships,
/// says when an update waits, carries the change log with the maintenance cover, and runs no release check on a SaaS host. Read only.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class VersionPageTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<JsonElement> VersionAsync(string code)
    {
        using var client = fx.Client(TenancyFixture.HostOf(code), fx.Token(code));
        using var response = await client.GetAsync("/api/cfg/licence/version", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    [Fact]
    public async Task FR_ADM_OPS_09_the_version_page_shows_installed_and_shipped_versions_an_update_waiting_and_the_change_log()
    {
        var code = "vp" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var page = await VersionAsync(code);
        var kernel = page.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("module").GetString() == "kernel");
        var shipped = fx.Migrations.TenantScripts(["kernel"]).Where(s => s.Module == "kernel").Max(s => s.Version);
        Assert.Equal(shipped, kernel.GetProperty("shipped").GetString());
        Assert.Equal(shipped, kernel.GetProperty("installed").GetString());
        Assert.False(kernel.GetProperty("updatePending").GetBoolean());
        Assert.False(page.GetProperty("updatePending").GetBoolean());
        var note = Assert.Single(page.GetProperty("changeLog").EnumerateArray(), n => n.GetProperty("version").GetString() == "1.0.0");
        Assert.Equal("releases.notes.1.0.0", note.GetProperty("notesKey").GetString());
        Assert.Equal("2026-12-08", note.GetProperty("releasedOn").GetString());
        Assert.False(page.GetProperty("check").GetProperty("available").GetBoolean()); // SaaS: no release folder check

        // The provider's hosts run a newer release than the customer's database: the page says an update waits.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                update cp.tenant_module_versions set installed_version = '202601010000'
                where module_id = 'kernel' and tenant_database_id = (select d.id from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1)
                """, Ct, code);
        }

        var waiting = await VersionAsync(code);
        Assert.True(waiting.GetProperty("updatePending").GetBoolean());
        var after = waiting.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("module").GetString() == "kernel");
        Assert.Equal("202601010000", after.GetProperty("installed").GetString());
        Assert.True(after.GetProperty("updatePending").GetBoolean());
    }
}
