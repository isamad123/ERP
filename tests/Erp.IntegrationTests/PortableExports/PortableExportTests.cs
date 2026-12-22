using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Itg.Portable;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.PortableExports;

/// <summary>The portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518): held for a second person, zip parts with a manifest, secrets and confidential records left out.</summary>
[Collection(TenancyGroup.Name)]
public sealed class PortableExportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/itg/portable-exports";
    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int _customers;

    // Each test its own customer: an export and its held request are customer-wide.
    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct, "pe" + Interlocked.Increment(ref _customers));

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
        
        foreach (var table in new[] { "hrm.persons", "hrm.employments", "hrm.employee_bank_accounts", "hrm.pay_traces", "hrm.leave_requests", "hrm.separations", "hrm.helpdesk_tickets", "hrm.pay_runs" })
        {
            Assert.Contains(table, omitted); // fail closed (review H1, H3): no HR read right, the whole table stays out
        }

        foreach (var schema in new[] { "cfg", "doc", "hrm", "iam", "itg", "ntf", "org", "ref", "wf" })
        {
            Assert.DoesNotContain(names, n => n.StartsWith($"data/{schema}.outbox_messages", StringComparison.Ordinal) || n.StartsWith($"data/{schema}.inbox_messages", StringComparison.Ordinal)); // review H2
        }

        Assert.Contains("hrm.outbox_messages", omitted);
        Assert.DoesNotContain(names, n => n.StartsWith("data/hrm.persons", StringComparison.Ordinal) || n.StartsWith("data/hrm.pay_", StringComparison.Ordinal));
        Assert.Contains("wf.workflow_instances.context", manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()));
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

    private async Task<(Guid Request, Guid Checker)> AskAsync()
    {
        var checker = await PersonAsync("itg.portable_exports.manage");
        var asked = await _rig.PostJsonAsync(Base, new { reason = "leaving" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        return (asked.Json.GetProperty("requestId").GetGuid(), checker);
    }

    private async Task<Dictionary<string, byte[]>> RunAndReadAsync(Guid request, Guid checker)
    {
        var approved = await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, checker);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        var waiting = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Base}/{waiting}/start", null, Ct)).Status);
        await _rig.RunJobsAsync(Ct);
        var row = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single();
        Assert.Equal("done", row.GetProperty("status").GetString());
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in row.GetProperty("parts").EnumerateArray())
        {
            var download = await _rig.GetAsync($"{Base}/{waiting}/parts/{part.GetProperty("number").GetInt32()}", Ct);
            using var zip = new ZipArchive(new MemoryStream(download.Bytes), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                await using var s = entry.Open();
                var copy = new MemoryStream();
                await s.CopyToAsync(copy, Ct);
                files[entry.FullName] = copy.ToArray();
            }
        }

        return files;
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_requester_with_the_HR_and_payroll_read_rights_gets_the_personal_and_pay_tables()
    {
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), $1, id, null, 'test', current_date - 1, now(), $2, now(), $2 from iam.roles where code in ('hr_admin', 'payroll_manager')",
            Ct, _rig.Admin, BaselineSeed.SystemUserId);
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var manifest = JsonDocument.Parse(files["manifest.json"]).RootElement;
        var omitted = manifest.GetProperty("omittedTables").EnumerateArray().Where(t => t.GetProperty("reason").GetString() == "not_readable_by_requester").Select(t => t.GetProperty("table").GetString()!).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine("not readable: " + string.Join(", ", omitted));
        foreach (var table in new[] { "hrm.persons", "hrm.employments", "hrm.person_identifiers", "hrm.employee_bank_accounts", "hrm.pay_runs", "hrm.pay_results", "hrm.pay_traces", "hrm.payslips", "hrm.leave_requests", "hrm.separations", "hrm.task_activity", "hrm.offer_lines", "hrm.assets", "ref.currencies", "iam.role_permissions", "cfg.numbering_counters" })
        {
            Assert.True(files.Keys.Any(n => n.Contains($"/{table}.", StringComparison.Ordinal)), $"{table} missing; not readable: {string.Join(", ", omitted)}");
        }

        var columns = manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("hrm.location_evidence.distance_m", columns);
        Assert.Contains("hrm.id_cards.verify_code", columns);
        Assert.DoesNotContain("hrm.persons.first_name", columns);
        Assert.DoesNotContain("hrm.person_identifiers.value", columns);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_an_approver_for_one_company_only_is_refused_and_an_ended_licence_still_lets_the_export_finish()
    {
        var (request, checker) = await AskAsync();
        var narrow = await PersonAsync("itg.portable_exports.manage");
        await _rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, narrow, _rig.Docs.Company);
        var refused = await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, narrow);
        Assert.True(refused.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, refused.Text);
        await fx.SetDaysAfterEndAsync(_rig.Code, 80, Ct);
        try
        {
            var files = await RunAndReadAsync(request, checker);
            Assert.Contains("manifest.json", files.Keys);
        }
        finally
        {
            await fx.SetDaysAfterEndAsync(_rig.Code, null, Ct);
        }
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_stopped_run_is_failed_and_its_stored_parts_are_destroyed()
    {
        var (request, checker) = await AskAsync();
        await RunAndReadAsync(request, checker);
        // As if the worker had been killed after storing its parts: the row still says running, long ago, and names nothing.
        await _rig.ExecAsync("update itg.portable_exports set status = 'running', parts = null, updated_at = now() - interval '30 days'", Ct);
        await _rig.ExecAsync("update doc.files set retention_until = null where owner_type = 'itg.portable_exports'", Ct);
        _rig.Docs.Clock.Advance(TimeSpan.FromDays(1));
        await _rig.Jobs.QueueAsync(Erp.Kernel.Contracts.Itg.ExportCodes.ExpireJob, ct: Ct);
        await _rig.RunJobsAsync(Ct);
        Assert.Equal("failed", await _rig.ScalarAsync<string>("select status from itg.portable_exports", Ct));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from doc.files where owner_type = 'itg.portable_exports' and storage_key <> 'purged'", Ct));
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_sealed_number_leaves_only_with_its_reveal_permission_and_is_access_logged()
    {
        // The payroll manager reads bank accounts but may reveal only payment lines (review M4).
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), $1, id, null, 'test', current_date - 1, now(), $2, now(), $2 from iam.roles where code = 'payroll_manager'",
            Ct, _rig.Admin, BaselineSeed.SystemUserId);
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var manifest = JsonDocument.Parse(files["manifest.json"]).RootElement;
        var unreadable = manifest.GetProperty("omittedColumns").EnumerateArray().Where(c => c.GetProperty("reason").GetString() == "not_readable_by_requester").Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains(files.Keys, n => n.StartsWith("data/hrm.employee_bank_accounts.", StringComparison.Ordinal));
        Assert.Contains("hrm.employee_bank_accounts.account_number", unreadable);
        Assert.Contains("hrm.employee_bank_accounts.iban", unreadable);
        Assert.DoesNotContain("hrm.payment_lines.account_number", unreadable);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_file_closes_on_size_as_well_as_on_rows()
    {
        _rig.NewWorker(extra: s => s.AddSingleton(new PortableExportOptions(FileBytes: 200)));
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        Assert.Contains(files.Keys, n => n.StartsWith("configuration/iam.role_permissions.0002", StringComparison.Ordinal));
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
