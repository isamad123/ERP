using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Releases;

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

        // The provider's hosts ship a file the customer's database has not run, named below its highest one (review H1: names sort by slice, not by
        // time): the highest version is the same, yet the page says an update waits.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                update cp.tenant_module_versions set files_count = files_count - 1, files_digest = 'a set without one file'
                where module_id = 'kernel' and tenant_database_id = (select d.id from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1)
                """, Ct, code);
        }

        var waiting = await VersionAsync(code);
        Assert.True(waiting.GetProperty("updatePending").GetBoolean());
        var after = waiting.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("module").GetString() == "kernel");
        Assert.Equal(shipped, after.GetProperty("installed").GetString());
        Assert.True(after.GetProperty("updatePending").GetBoolean());
    }

    [Fact]
    public async Task FR_ADM_OPS_09_S163a_review_M5_the_installation_check_passes_a_genuine_unsigned_folder_and_names_a_changed_file()
    {
        var folder = Directory.CreateDirectory(fx.TempFile("release-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "api"));
        await File.WriteAllTextAsync(Path.Combine(folder, "VERSION"), "1.0.0", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "api", "Erp.Host.Api.dll"), "host", Ct);
        var manifest = ReleaseManifest.FromFolder(folder, "erp", "1.0.0", "0000000", DateTimeOffset.UnixEpoch);
        await File.WriteAllTextAsync(Path.Combine(folder, ReleaseManifest.FileName), new SignedRelease(manifest, null, null).ToFileJson(), Ct);

        // As the package writes it (S1.53b): the manifest unsigned, the archive's checksum file signed beside it. Not a problem; the page says so in a note.
        var genuine = await ReleaseVersions.CheckFolderAsync(fx.Options.ConnectionString, folder, fx.Clock.UtcNow, Ct);
        Assert.True(genuine.Available);
        Assert.Empty(genuine.Problems);
        Assert.Null(genuine.SignatureValid);
        Assert.Equal(2, genuine.Files);

        // A changed file is named.
        await File.WriteAllTextAsync(Path.Combine(folder, "api", "Erp.Host.Api.dll"), "changed", Ct);
        var changed = await ReleaseVersions.CheckFolderAsync(fx.Options.ConnectionString, folder, fx.Clock.UtcNow, Ct);
        Assert.Contains(changed.Problems, p => p.Contains("api/Erp.Host.Api.dll", StringComparison.Ordinal));

        // A signature that is there must verify against the vendor's update keys: one made by an unknown key is a problem.
        using var unknown = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var fresh = ReleaseManifest.FromFolder(folder, "erp", "1.0.0", "0000000", DateTimeOffset.UnixEpoch);
        await File.WriteAllTextAsync(Path.Combine(folder, ReleaseManifest.FileName), SignedRelease.Sign(fresh, "unknown-key", unknown.ExportPkcs8PrivateKeyPem()).ToFileJson(), Ct);
        var forged = await ReleaseVersions.CheckFolderAsync(fx.Options.ConnectionString, folder, fx.Clock.UtcNow, Ct);
        Assert.False(forged.SignatureValid);
        Assert.Equal("signature", forged.Problems[0]);
    }
}
