using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.IntegrationTests.PortableExports;

/// <summary>The portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518): held for a second person, zip parts with a manifest, secrets and confidential records left out.</summary>
[Collection(TenancyGroup.Name)]
public sealed class PortableExportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/itg/portable-exports";
    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct, "pe");

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private async Task<Guid> PersonAsync(params string[] permissions)
    {
        var user = await _rig.Docs.UserAsync(Ct);
        var role = Guid.CreateVersion7();
        await _rig.ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Exporter\"}', 'tenant', now(), $3, now(), $3)", Ct, role, "pe" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
        await _rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, permissions);
        await _rig.ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, null, 'test', current_date - 1, now(), $4, now(), $4)",
            Ct, Guid.CreateVersion7(), user, role, BaselineSeed.SystemUserId);
        return user;
    }

    [Fact]
    public async Task FR_ADM_DAT_09_an_approved_export_writes_the_business_data_with_a_manifest_and_leaves_out_secrets_and_only_the_requester_downloads()
    {
        var checker = await PersonAsync("itg.portable_exports.manage");
        const string account = "TEST-ACCOUNT-1234567";
        var keys = await TenantFieldKeys.LoadAsync(fx.Secrets, _rig.Code, Ct);
        await _rig.ExecAsync("insert into org.company_registrations (id, company_id, kind, authority, value, value_hmac, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, 'ntn', 'none', $3, $4, current_date, now(), $5, now(), $5)",
            Ct, Guid.CreateVersion7(), _rig.Docs.Company, keys.Encrypt(Encoding.UTF8.GetBytes(account), "org.company_registrations.value"), new byte[32], BaselineSeed.SystemUserId);
        var asked = await _rig.PostJsonAsync(Base, new { reason = "leaving" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.PostJsonAsync(Base, new { reason = "again" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _rig.PostJsonAsync($"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _rig.PostJsonAsync($"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, checker);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        var pending = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single();
        Assert.Equal("approved", pending.GetProperty("status").GetString());
        var waiting = pending.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync($"{Base}/{waiting}/start", null, Ct, checker)).Status);
        var started = await _rig.PostJsonAsync($"{Base}/{waiting}/start", null, Ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Text);
        await _rig.RunJobsAsync(Ct);

        var list = (await _rig.GetAsync(Base, Ct)).Json;
        var row = list.EnumerateArray().Single();
        Assert.True(row.GetProperty("status").GetString() == "done", list.GetRawText());
        var id = row.GetProperty("id").GetGuid();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in row.GetProperty("parts").EnumerateArray())
        {
            var number = part.GetProperty("number").GetInt32();
            var download = await _rig.GetAsync($"{Base}/{id}/parts/{number}", Ct);
            Assert.True(download.Status == HttpStatusCode.OK, download.Text);
            Assert.Equal(part.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(download.Bytes)));
            using var zip = new ZipArchive(new MemoryStream(download.Bytes), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                await using var s = entry.Open();
                var copy = new MemoryStream();
                await s.CopyToAsync(copy, Ct);
                files[entry.FullName] = copy.ToArray();
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await _rig.GetAsync($"{Base}/{id}/parts/{number}", Ct, checker)).Status);
        }

        var manifestBytes = files["manifest.json"];
        Assert.Equal(row.GetProperty("manifestSha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(manifestBytes)));
        var manifest = JsonDocument.Parse(manifestBytes).RootElement;
        foreach (var file in manifest.GetProperty("files").EnumerateArray())
        {
            Assert.Equal(file.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(files[file.GetProperty("name").GetString()!])));
        }

        var omitted = manifest.GetProperty("omittedTables").EnumerateArray().Select(t => t.GetProperty("table").GetString()).ToList();
        foreach (var table in new[] { "iam.user_credentials", "iam.sessions", "hrm.cases", "hrm.case_notes", "hrm.review_assignments", "hrm.survey_holds" })
        {
            Assert.Contains(table, omitted);
        }

        var names = files.Keys.ToList();
        Assert.DoesNotContain(names, n => n.StartsWith("data/aud.", StringComparison.Ordinal) || n.Contains("user_credentials", StringComparison.Ordinal) || n.Contains("hrm.cases.", StringComparison.Ordinal));
        var columns = manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("iam.api_clients.secret_hash", columns);
        Assert.Contains(names, n => n.StartsWith("data/iam.users.", StringComparison.Ordinal));
        Assert.Contains(names, n => n.StartsWith("configuration/iam.roles.", StringComparison.Ordinal));
        var users = Encoding.UTF8.GetString(files[names.First(n => n.StartsWith("data/iam.users.", StringComparison.Ordinal))]);
        Assert.Contains("\"username\"", users, StringComparison.Ordinal);
        // Run with the requester's rights only: a tenant administrator holds no HR read right, so HR's sensitive columns are left out and named (R-1604).
        var unreadable = manifest.GetProperty("omittedColumns").EnumerateArray().Where(c => c.GetProperty("reason").GetString() == "not_readable_by_requester").Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("hrm.employee_bank_accounts.account_number", unreadable);
        Assert.Contains("hrm.persons.first_name", unreadable);
        Assert.Contains(names, n => n == "WATERMARK.txt");
        Assert.Contains(manifest.GetProperty("requestedBy").GetString()!, Encoding.UTF8.GetString(files["WATERMARK.txt"]), StringComparison.Ordinal);
        Assert.Equal(_rig.Admin.ToString("D"), manifest.GetProperty("requestedBy").GetString());
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.access_log where action = 'export' and actor_user_id = $1", Ct, _rig.Admin) > 0);
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'itg.portable_export.completed'", Ct));
        var registrations = Encoding.UTF8.GetString(files[names.First(n => n.StartsWith("data/org.company_registrations.", StringComparison.Ordinal))]);
        Assert.Contains(account, registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("value_hmac", registrations, StringComparison.Ordinal);
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type like 'itg.portable_export.%'", Ct) >= 2);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_only_a_holder_of_the_permission_may_ask_and_a_reason_is_required()
    {
        var plain = await PersonAsync("itg.exports.run");
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync(Base, new { reason = "x" }, Ct, plain)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.GetAsync(Base, Ct, plain)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.PostJsonAsync(Base, new { reason = " " }, Ct)).Status);
    }
}
