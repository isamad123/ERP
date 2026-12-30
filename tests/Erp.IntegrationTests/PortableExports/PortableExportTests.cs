using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Itg.Portable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.PortableExports;

/// <summary>The portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518): held for a second person, zip parts with a manifest, secrets and confidential records left out.</summary>
[Collection(TenancyGroup.Name)]
public sealed partial class PortableExportTests(TenancyFixture fx) : IAsyncLifetime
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
        // Review S1.74d3 H1: the finished copy itself says what is missing, by area, before anybody downloads it. A tenant administrator's copy holds nothing of people or pay.
        var left = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single(e => e.GetProperty("status").GetString() == "done").GetProperty("leftOut").EnumerateArray()
            .Where(l => l.GetProperty("reason").GetString() == "not_readable_by_requester").ToDictionary(l => l.GetProperty("area").GetString()!);
        foreach (var area in new[] { "hrm.pay", "hrm.people", "hrm.time", "hrm.talent" })
        {
            Assert.True(left[area].GetProperty("whole").GetBoolean() && left[area].GetProperty("tables").GetInt32() > 5, area);
        }

        Assert.Equal(omitted.Count(t => t is not null), (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single(e => e.GetProperty("status").GetString() == "done").GetProperty("leftOut").EnumerateArray().Sum(l => l.GetProperty("tables").GetInt32()));
        Assert.DoesNotContain(names, n => n.StartsWith("data/hrm.persons", StringComparison.Ordinal) || n.StartsWith("data/hrm.pay_", StringComparison.Ordinal));
        Assert.Contains("wf.workflow_instances.context", manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()));
        Assert.Contains(names, n => n == "WATERMARK.txt");
        Assert.Contains(manifest.GetProperty("requestedBy").GetString()!, Encoding.UTF8.GetString(files["WATERMARK.txt"]), StringComparison.Ordinal);
        Assert.Equal(_rig.Admin.ToString("D"), manifest.GetProperty("requestedBy").GetString());
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.access_log where action = 'export' and actor_user_id = $1", Ct, _rig.Admin) > 0);
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'itg.portable_export.completed'", Ct));
        var registrations = Encoding.UTF8.GetString(files[names.First(n => n.StartsWith("data/org.company_registrations.", StringComparison.Ordinal))]);
        Assert.Contains(account, registrations, StringComparison.Ordinal);
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'itg.portable_export.completed' and details::text like '%\"username\"%'", Ct) == 1, "a column the masking profile rules on counts as sensitive");
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.access_log where action = 'export' and entity_type = 'org.company_registrations'", Ct) > 0);
        Assert.DoesNotContain("value_hmac", registrations, StringComparison.Ordinal);
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type like 'itg.portable_export.%'", Ct) >= 2);
    }

    /// <summary>An employee of this customer raises a request at the helpdesk through the product.</summary>
    private async Task<Guid> RaiseTicketAsync(string text)
    {
        var h = AccessHarness.Over(fx, _rig.Docs);
        ReportOrg.AvoidMidnight(h);
        var org = await ReportOrg.CreateAsync(h, withPolicy: false);
        var (_, requester) = await org.HireAsync("employee");
        async Task<Guid> MadeAsync(Guid user, string path, object body)
        {
            var made = await h.PostAsync(user, "/api/hrm/helpdesk" + path, body, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var queue = await MadeAsync(org.Approver, "/queues", new { companyId = org.Company, code = "pay", name = new { en = "Payroll queries", ur = "پے رول سوالات" } });
        var category = await MadeAsync(org.Approver, "/categories", new
        {
            companyId = org.Company, code = "slip", name = new { en = "Payslip", ur = "پے سلپ" }, queueId = queue, responseHours = 8, resolutionHours = 48, hoursBasis = "calendar", routing = Array.Empty<object>(),
        });
        return await MadeAsync(requester, "/tickets", new { categoryId = category, subject = "Wrong month", body = text });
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
        const string text = "Please check the March payslip: opened only in the copy.";
        var ticket = await RaiseTicketAsync(text);
        Assert.Equal(0L, await _rig.ScalarAsync<long>("select count(*) from hrm.helpdesk_messages where position(convert_to('payslip', 'UTF8') in body) > 0", Ct));
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);

        // Review S1.74d4 R1 (R-2575): a message of a real request is sealed in the database and stands opened in the copy, with its request.
        string Of(string table) => string.Concat(files.Where(f => f.Key.Contains($"/{table}.", StringComparison.Ordinal)).Select(f => Encoding.UTF8.GetString(f.Value)));
        Assert.Contains(text, Of("hrm.helpdesk_messages"), StringComparison.Ordinal);
        Assert.Contains(ticket.ToString("D"), Of("hrm.helpdesk_messages"), StringComparison.Ordinal);
        Assert.Contains(ticket.ToString("D"), Of("hrm.helpdesk_tickets"), StringComparison.Ordinal);
        var manifest = JsonDocument.Parse(files["manifest.json"]).RootElement;
        var omitted = manifest.GetProperty("omittedTables").EnumerateArray().Where(t => t.GetProperty("reason").GetString() == "not_readable_by_requester").Select(t => t.GetProperty("table").GetString()!).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine("not readable: " + string.Join(", ", omitted));
        foreach (var table in new[] { "hrm.persons", "hrm.employments", "hrm.person_identifiers", "hrm.employee_bank_accounts", "hrm.pay_runs", "hrm.pay_results", "hrm.pay_traces", "hrm.payslips", "hrm.early_salary_releases", "hrm.early_salary_transactions", "hrm.leave_requests", "hrm.separations", "hrm.task_activity", "hrm.offer_lines", "hrm.assets", "ref.currencies", "iam.role_permissions", "cfg.numbering_counters" })
        {
            Assert.True(files.Keys.Any(n => n.Contains($"/{table}.", StringComparison.Ordinal)), $"{table} missing; not readable: {string.Join(", ", omitted)}");
        }

        var columns = manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("hrm.location_evidence.distance_m", columns);
        Assert.Contains("hrm.id_cards.verify_code", columns);
        Assert.DoesNotContain("hrm.persons.first_name", columns);
        Assert.DoesNotContain("hrm.person_identifiers.value", columns);
        var left = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single().GetProperty("leftOut").EnumerateArray().Where(l => l.GetProperty("reason").GetString() == "not_readable_by_requester").ToList();
        Assert.DoesNotContain(left, l => l.GetProperty("whole").GetBoolean() && l.GetProperty("area").GetString() is "hrm.pay" or "hrm.people");

        // Review S1.74d3 L9: a table no permission opens is in nobody's copy and never reads as a right this person lacks.
        var nobodys = manifest.GetProperty("omittedTables").EnumerateArray().Where(t => t.GetProperty("reason").GetString() == "no_permission").Select(t => t.GetProperty("table").GetString()!).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine("no permission: " + string.Join(", ", nobodys));
        Assert.Contains("hrm.check_ins", nobodys);
        Assert.DoesNotContain("hrm.check_ins", omitted);

        // L6: what the holder of one right sees in the product is in their copy.
        foreach (var table in new[] { "hrm.helpdesk_tickets", "hrm.helpdesk_messages", "hrm.resources", "hrm.resource_assignments", "iam.api_client_usage", "iam.security_alert_rules", "itg.accounting_event_exports" })
        {
            Assert.DoesNotContain(table, nobodys);
            Assert.DoesNotContain(table, omitted);
            Assert.Contains(files.Keys, n => n.Contains($"/{table}.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task FR_ADM_DAT_09_an_approver_for_one_company_only_is_refused_and_an_ended_licence_still_lets_the_export_finish()
    {
        // With one company a role for it covers the whole customer (S1.94, R-2981): this customer has two.
        await _rig.ExecAsync("""
            insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'PESECOND', '{"en":"Second"}', 'Second', 'PK', 'PKR', 'en', 'none', 'active', now(), $2, now(), $2)
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        var (request, checker) = await AskAsync();
        var narrow = await PersonAsync("itg.portable_exports.manage");
        await _rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, narrow, _rig.Docs.Company);
        var refused = await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, narrow);
        Assert.True(refused.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, refused.Text);
        Assert.NotEqual(HttpStatusCode.OK, (await _rig.PostJsonAsync($"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, narrow)).Status);
        await fx.SetDaysAfterEndAsync(_rig.Code, 80, Ct);
        try
        {
            // Review S1.74d3 H2: the general list of waiting changes is closed now; the copy's own list shows this request, and only to whoever may see it.
            Assert.Equal(HttpStatusCode.Forbidden, (await _rig.GetAsync("/api/iam/maker-checker-requests/pending", Ct, checker)).Status);
            var waiting = (await _rig.GetAsync($"{Base}/waiting", Ct, checker)).Json.EnumerateArray().Single();
            Assert.Equal((request, false, true, "leaving"), (waiting.GetProperty("requestId").GetGuid(), waiting.GetProperty("mine").GetBoolean(), waiting.GetProperty("canApprove").GetBoolean(), waiting.GetProperty("reason").GetString()));
            var own = (await _rig.GetAsync($"{Base}/waiting", Ct)).Json.EnumerateArray().Single();
            Assert.Equal((true, false), (own.GetProperty("mine").GetBoolean(), own.GetProperty("canApprove").GetBoolean()));
            Assert.Equal(HttpStatusCode.Forbidden, (await _rig.GetAsync($"{Base}/waiting", Ct, narrow)).Status);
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

    private async Task GiveAsync(params string[] roles) =>
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), $1, id, null, 'test', current_date - 1, now(), $2, now(), $2 from iam.roles where code = any($3)",
            Ct, _rig.Admin, BaselineSeed.SystemUserId, roles);

    /// <summary>Rows without their parent records, written past the foreign keys: the export reads rows, not the services that make them.</summary>
    private async Task SeedAsync(string sql, params object[] values)
    {
        var builder = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = TenantLogins.DatabaseName(_rig.Code), Pooling = false };
        await using var c = new NpgsqlConnection(builder.ConnectionString);
        await c.OpenAsync(Ct);
        await using (var replica = new NpgsqlCommand("set session_replication_role = replica", c))
        {
            await replica.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private static string All(Dictionary<string, byte[]> files) => string.Concat(files.Values.Select(Encoding.UTF8.GetString));

    [Fact]
    public async Task FR_ADM_DAT_09_rows_the_product_hides_from_HR_are_not_in_HRs_export()
    {
        await GiveAsync("hr_admin");
        const string Std = "id, company_id, created_at, created_by, updated_at, updated_by";
        foreach (var (visibility, marker) in new[] { ("private", "MARK-PRIVATE-FEEDBACK"), ("shared", "MARK-SHARED-FEEDBACK") })
        {
            await SeedAsync($"insert into hrm.feedback_entries ({Std}, kind, from_employment_id, to_employment_id, body, visibility) values (gen_random_uuid(), $1, now(), $2, now(), $2, 'feedback', gen_random_uuid(), gen_random_uuid(), '{marker}', '{visibility}')", _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        foreach (var (salary, marker) in new[] { (true, "MARK-SALARY-LETTER"), (false, "MARK-PLAIN-LETTER") })
        {
            await SeedAsync($$"""insert into hrm.employee_letters ({{Std}}, status, letter_no, employment_id, template_id, letter_type, data, contains_salary) values (gen_random_uuid(), $1, now(), $2, now(), $2, 'draft', '{{marker}}', gen_random_uuid(), gen_random_uuid(), 'experience', '{"v":"{{marker}}"}', {{(salary ? "true" : "false")}})""", _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var all = All(files);
        Assert.Contains("MARK-SHARED-FEEDBACK", all, StringComparison.Ordinal);
        Assert.Contains("MARK-PLAIN-LETTER", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-PRIVATE-FEEDBACK", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-SALARY-LETTER", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("hrm.compensation_assignments", false)]
    [InlineData("hrm.compensation_lines", false)]
    public async Task G9_FR_ADM_DAT_09_FR_HRM_DOC_08_R3302_a_letter_that_states_a_salary_is_in_the_copy_only_where_the_field_rules_show_salaries(string? masked, bool there)
    {
        await GiveAsync("payroll_manager");
        if (masked is not null)
        {
            await _rig.ExecAsync("delete from iam.field_policies where resource_type = $1 and role_id = (select id from iam.roles where code = 'payroll_manager')", Ct, masked);
            await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, $1, 'class:salary', 'masked', now(), $2, now(), $2 from iam.roles where code = 'payroll_manager'", Ct, masked, BaselineSeed.SystemUserId);
        }

        foreach (var (salary, marker) in new[] { (true, "MARK-SALARY-LETTER"), (false, "MARK-PLAIN-LETTER") })
        {
            await SeedAsync($$"""insert into hrm.employee_letters (id, company_id, created_at, created_by, updated_at, updated_by, status, letter_no, employment_id, template_id, letter_type, data, contains_salary) values (gen_random_uuid(), $1, now(), $2, now(), $2, 'draft', '{{marker}}', gen_random_uuid(), gen_random_uuid(), 'experience', '{"v":"{{marker}}"}', {{(salary ? "true" : "false")}})""", _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        var (_, _, all) = await ExportAsync();
        Assert.DoesNotContain("MARK-PLAIN-LETTER", all, StringComparison.Ordinal); // HR's, as on the page of letters (R-3526)
        Assert.Equal(there, all.Contains("MARK-SALARY-LETTER", StringComparison.Ordinal));
    }

    /// <summary>The copy of all data asks the same right as the page (R-3526).</summary>
    [Fact]
    public async Task R3526_FR_ADM_DAT_09_the_copy_of_all_data_asks_for_letters_what_the_page_asks()
    {
        await GiveAsync("auditor");
        foreach (var (status, salary, marker) in new[] { ("draft", false, "MARK-PLAIN-DRAFT"), ("issued", false, "MARK-PLAIN-GIVEN"), ("issued", true, "MARK-SALARY-GIVEN") })
        {
            await SeedAsync($$"""insert into hrm.employee_letters (id, company_id, created_at, created_by, updated_at, updated_by, status, letter_no, employment_id, template_id, letter_type, data, contains_salary) values (gen_random_uuid(), $1, now(), $2, now(), $2, '{{status}}', '{{marker}}', gen_random_uuid(), gen_random_uuid(), 'experience', '{"v":"{{marker}}"}', {{(salary ? "true" : "false")}})""", _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        var all = (await ExportAsync()).All;
        foreach (var marker in new[] { "MARK-PLAIN-DRAFT", "MARK-PLAIN-GIVEN", "MARK-SALARY-GIVEN" })
        {
            Assert.DoesNotContain(marker, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task R3524_FR_ADM_DAT_09_the_copy_of_all_data_holds_the_requesters_own_letters_once_they_are_given()
    {
        await GiveAsync("hr_admin", "payroll_manager");
        const string Std = "id, company_id, created_at, created_by, updated_at, updated_by";
        foreach (var (user, letters) in new[] { (_rig.Admin, new[] { ("draft", "MARK-OWN-DRAFT"), ("issued", "MARK-OWN-GIVEN") }), (Guid.NewGuid(), [("draft", "MARK-OTHER-DRAFT")]) })
        {
            var employment = Guid.CreateVersion7();
            await SeedAsync($"insert into hrm.employments ({Std}, person_id, employee_no, employee_type, joining_date, service_start_date, status, user_ref) values ($1, $2, now(), $3, now(), $3, gen_random_uuid(), $4, 'permanent', '2026-01-01', '2026-01-01', 'active', $5)",
                employment, _rig.Docs.Company, BaselineSeed.SystemUserId, "W" + Guid.NewGuid().ToString("N")[..8], user);
            foreach (var (status, marker) in letters)
            {
                await SeedAsync($$"""insert into hrm.employee_letters ({{Std}}, status, letter_no, employment_id, template_id, letter_type, data) values (gen_random_uuid(), $1, now(), $2, now(), $2, '{{status}}', '{{marker}}', $3, gen_random_uuid(), 'experience', '{"v":"{{marker}}"}')""",
                    _rig.Docs.Company, BaselineSeed.SystemUserId, employment);
            }
        }

        var all = (await ExportAsync()).All;
        Assert.Contains("MARK-OTHER-DRAFT", all, StringComparison.Ordinal);
        Assert.Contains("MARK-OWN-GIVEN", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-OWN-DRAFT", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S1100_R_3161_FR_ADM_DAT_09_what_was_done_to_the_requesters_own_loan_is_not_in_their_copy()
    {
        await GiveAsync("hr_admin", "payroll_manager");
        const string Std = "id, company_id, created_at, created_by, updated_at, updated_by";
        foreach (var (user, marker) in new[] { (_rig.Admin, "MARK-OWN-LOAN"), (Guid.NewGuid(), "MARK-OTHER-LOAN") })
        {
            var (employment, loan) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            await SeedAsync($"insert into hrm.employments ({Std}, person_id, employee_no, employee_type, joining_date, service_start_date, status, user_ref) values ($1, $2, now(), $3, now(), $3, gen_random_uuid(), $4, 'permanent', '2026-01-01', '2026-01-01', 'active', $5)",
                employment, _rig.Docs.Company, BaselineSeed.SystemUserId, "L" + Guid.NewGuid().ToString("N")[..8], user);
            await SeedAsync($"insert into hrm.loans ({Std}, loan_no, employment_id, loan_type_id, principal, currency_code, installments, start_period_id, status) values ($1, $2, now(), $3, now(), $3, $4, $5, gen_random_uuid(), 100, 'PKR', 1, gen_random_uuid(), 'active')",
                loan, _rig.Docs.Company, BaselineSeed.SystemUserId, "LN" + Guid.NewGuid().ToString("N")[..8], employment);
            await SeedAsync("insert into hrm.loan_adjustments (id, company_id, loan_id, installment_id, action, reason, created_at, created_by) values (gen_random_uuid(), $1, $2, gen_random_uuid(), 'hold', $3, now(), $4)",
                _rig.Docs.Company, loan, marker, BaselineSeed.SystemUserId);
        }

        var all = (await ExportAsync()).All;
        Assert.Contains("MARK-OTHER-LOAN", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-OWN-LOAN", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_custom_records_restricted_to_roles_or_deleted_are_not_in_the_export()
    {
        const string Std = "id, created_at, created_by, updated_at, updated_by";
        foreach (var (code, roles) in new[] { ("open_obj", "[]"), ("closed_obj", "[\"hr_admin\"]") })
        {
            await SeedAsync($$"""insert into cfg.custom_objects ({{Std}}, code, name_i18n, fields, read_roles, write_roles, status) values (gen_random_uuid(), now(), $1, now(), $1, '{{code}}', '{"en":"x"}', '[]', '{{roles}}', '[]', 'active')""", BaselineSeed.SystemUserId);
        }

        foreach (var (code, deleted, marker) in new[] { ("open_obj", false, "MARK-OPEN-RECORD"), ("open_obj", true, "MARK-DELETED-RECORD"), ("closed_obj", false, "MARK-RESTRICTED-RECORD") })
        {
            await SeedAsync($$"""insert into cfg.custom_records ({{Std}}, company_id, object_id, number, data, is_deleted) select gen_random_uuid(), now(), $1, now(), $1, $2, id, '{{marker}}', '{"v":"{{marker}}"}', {{(deleted ? "true" : "false")}} from cfg.custom_objects where code = '{{code}}'""", BaselineSeed.SystemUserId, _rig.Docs.Company);
        }

        var (request, checker) = await AskAsync();
        var all = All(await RunAndReadAsync(request, checker));
        Assert.Contains("MARK-OPEN-RECORD", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-DELETED-RECORD", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-RESTRICTED-RECORD", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_field_hidden_by_the_requesters_own_rule_stays_out_of_a_table_opened_by_another_permission()
    {
        await GiveAsync("hr_admin");
        await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, 'hrm.task_submissions', 'recipient_name', 'hidden', now(), $1, now(), $1 from iam.roles where code = 'hr_admin'", Ct, BaselineSeed.SystemUserId);
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var columns = JsonDocument.Parse(files["manifest.json"]).RootElement.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("hrm.task_submissions.recipient_name", columns);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_reveal_right_over_ones_own_records_only_opens_nobodys_number()
    {
        await GiveAsync("hr_admin");
        // The reveal permission is taken out of the HR role and given by a role whose data scope is the holder's own records (review R3).
        await _rig.ExecAsync("delete from iam.role_permissions where permission_id in (select id from iam.permissions where code = 'hrm.person_identifiers.reveal')", Ct);
        var narrow = await PersonAsync("hrm.person_identifiers.reveal");
        await _rig.ExecAsync("update iam.role_data_scopes set data_scope_id = (select id from iam.data_scopes where code = 'own') where role_id in (select role_id from iam.user_roles where user_id = $1)", Ct, narrow);
        await _rig.ExecAsync("update iam.user_roles set user_id = $2 where user_id = $1", Ct, narrow, _rig.Admin);
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var columns = JsonDocument.Parse(files["manifest.json"]).RootElement.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList();
        Assert.Contains("hrm.person_identifiers.value", columns);
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("salary")]
    public async Task FR_ADM_DAT_09_GHR_06_R_2620_early_salary_stays_out_without_the_pay_results_right_and_salary_class(string missing)
    {
        await GiveAsync("hr_admin", "payroll_manager");
        if (missing == "permission")
        {
            await TakeAwayAsync("hrm.pay.results.read");
        }
        else
        {
            // The salary class of pay results is hidden; the early salary tables' own rules still allow it.
            await _rig.ExecAsync("delete from iam.field_policies where resource_type = 'hrm.pay_results' and role_id in (select id from iam.roles where code in ('hr_admin', 'payroll_manager'))", Ct);
            await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, 'hrm.pay_results', 'class:salary', 'hidden', now(), $1, now(), $1 from iam.roles where code in ('hr_admin', 'payroll_manager')", Ct, BaselineSeed.SystemUserId);
        }

        var (_, tables, _) = await ExportAsync();
        Assert.Contains("hrm.early_salary_releases", tables);
        Assert.Contains("hrm.early_salary_transactions", tables);
    }

    private Task TakeAwayAsync(params string[] permissions) =>
        _rig.ExecAsync("delete from iam.role_permissions where permission_id in (select id from iam.permissions where code = any($1))", Ct, (object)permissions);

    /// <summary>The permission moves to a role of the requester whose data scope is their own records only.</summary>
    private async Task OwnRecordsOnlyAsync(string permission)
    {
        await TakeAwayAsync(permission);
        var narrow = await PersonAsync(permission);
        await _rig.ExecAsync("update iam.role_data_scopes set data_scope_id = (select id from iam.data_scopes where code = 'own') where role_id in (select role_id from iam.user_roles where user_id = $1)", Ct, narrow);
        await _rig.ExecAsync("update iam.user_roles set user_id = $2 where user_id = $1", Ct, narrow, _rig.Admin);
    }

    private async Task<(List<string?> Columns, List<string?> Tables, string All)> ExportAsync()
    {
        var (request, checker) = await AskAsync();
        var files = await RunAndReadAsync(request, checker);
        var manifest = JsonDocument.Parse(files["manifest.json"]).RootElement;
        return (manifest.GetProperty("omittedColumns").EnumerateArray().Select(c => c.GetProperty("column").GetString()).ToList(),
            // Left out whole; a table that only misses some rows ("rows": "some") is exported.
            manifest.GetProperty("omittedTables").EnumerateArray().Where(t => !t.TryGetProperty("rows", out _)).Select(t => t.GetProperty("table").GetString()).ToList(), All(files));
    }

    [Theory]
    [InlineData("hrm.separations.exit_data", "hrm.separations.rehire_note")]
    [InlineData("hrm.separations.exit_data", "hrm.separations.is_rehire_eligible")]
    [InlineData("hrm.offers.read_amounts", "hrm.offers.terms_text")]
    [InlineData("hrm.assets.read_value", "hrm.assets.serial")]
    [InlineData("hrm.assets.read_value", "hrm.assets.recovery_value")]
    [InlineData("hrm.scorecards.read_all", "hrm.applications.score_summary")]
    [InlineData("hrm.headcount_plans.manage,hrm.headcount_plans.approve", "hrm.headcount_plans.budget_amount")]
    [InlineData("hrm.headcount_plans.manage,hrm.headcount_plans.approve", "hrm.headcount_plan_lines.line_budget")]
    public async Task FR_ADM_DAT_09_a_column_the_screens_show_only_with_a_further_permission_needs_it_here_too(string permissions, string column)
    {
        await GiveAsync("hr_admin");
        await TakeAwayAsync(permissions.Split(','));
        // The requester may read the column itself (some are salary class, hidden from HR Admin), so only the further permission keeps it out.
        var dot = column.LastIndexOf('.');
        await _rig.ExecAsync("delete from iam.field_policies where resource_type = $1 and field_key = $2", Ct, column[..dot], column[(dot + 1)..]);
        await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, $1, $2, 'read_only', now(), $3, now(), $3 from iam.roles where code = 'hr_admin'", Ct, column[..dot], column[(dot + 1)..], BaselineSeed.SystemUserId);
        var (columns, tables, _) = await ExportAsync();
        Assert.DoesNotContain(column[..column.LastIndexOf('.')], tables); // the table is there; only the column stays out
        Assert.Contains(column, columns);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_who_answered_a_survey_or_voted_and_webhook_event_content_never_leave()
    {
        await GiveAsync("hr_admin");
        var (columns, tables, _) = await ExportAsync();
        foreach (var table in new[] { "hrm.survey_invites", "hrm.poll_receipts", "hrm.kb_votes" })
        {
            Assert.Contains(table, tables);
        }

        Assert.DoesNotContain("itg.webhook_deliveries", tables);
        Assert.Contains("itg.webhook_deliveries.payload", columns);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_papers_of_a_restricted_type_stay_out_when_the_requester_may_not_read_them()
    {
        await GiveAsync("hr_admin");
        await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, 'hrm.employee_documents', 'restricted_paper', 'hidden', now(), $1, now(), $1 from iam.roles where code = 'hr_admin'", Ct, BaselineSeed.SystemUserId);
        foreach (var (type, marker) in new[] { ("police_certificate", "MARK-RESTRICTED-PAPER"), ("degree", "MARK-PLAIN-PAPER") })
        {
            await SeedAsync($"insert into hrm.employee_documents (id, company_id, created_at, created_by, updated_at, updated_by, status, employment_id, document_type, title) values (gen_random_uuid(), $1, now(), $2, now(), $2, 'verified', gen_random_uuid(), '{type}', '{marker}')", _rig.Docs.Company, BaselineSeed.SystemUserId);
        }

        var (_, _, all) = await ExportAsync();
        Assert.Contains("MARK-PLAIN-PAPER", all, StringComparison.Ordinal);
        Assert.DoesNotContain("MARK-RESTRICTED-PAPER", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_hidden_custom_field_keeps_the_custom_column_out()
    {
        await GiveAsync("hr_admin");
        await _rig.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) select gen_random_uuid(), id, 'hrm.leave_requests', 'custom.badge', 'hidden', now(), $1, now(), $1 from iam.roles where code = 'hr_admin'", Ct, BaselineSeed.SystemUserId);
        var (columns, tables, _) = await ExportAsync();
        Assert.DoesNotContain("hrm.leave_requests", tables);
        Assert.Contains("hrm.leave_requests.custom", columns);
    }

    [Theory]
    [InlineData("payroll_manager", "hrm.pay.trace.read", "hrm.pay_traces")]
    [InlineData("hr_admin", "hrm.candidates.read", "hrm.candidate_consents")]
    public async Task FR_ADM_DAT_09_a_right_over_ones_own_records_does_not_open_a_child_table(string role, string permission, string table)
    {
        await GiveAsync(role);
        await OwnRecordsOnlyAsync(permission);
        var (_, tables, _) = await ExportAsync();
        Assert.Contains(table, tables);
    }

    [Fact]
    public async Task FR_ADM_DAT_09_every_table_of_the_business_schemas_has_a_recorded_decision()
    {
        var tables = await _rig.ScalarAsync<string>("select string_agg(n.nspname || '.' || t.relname, ',') from pg_class t join pg_namespace n on n.oid = t.relnamespace where t.relkind in ('r', 'p') and not t.relispartition and n.nspname = any($1)", Ct, (object)Erp.Kernel.Application.Itg.PortableExportRules.Schemas.ToArray());
        var undecided = tables.Split(',').Where(t => Erp.Kernel.Application.Itg.PortableExportRules.TableOmitted(t) == Erp.Kernel.Application.Itg.PortableExportRules.Unreviewed).ToList();
        Assert.True(undecided.Count == 0, "Decide these in PortableExportRules (exported, exported with a row rule, or left out): " + string.Join(", ", undecided));
    }

    [Fact]
    public async Task FR_ADM_DAT_09_a_worker_that_stops_in_the_middle_leaves_no_parts_behind()
    {
        _rig.NewWorker(extra: s =>
        {
            s.AddSingleton(new PortableExportOptions(PartBytes: 1));
            s.RemoveAll<IFileStore>();
            s.AddSingleton<IFileStore>(new StoppingStore(new LocalFolderFileStore(_rig.Docs.Root), after: 3));
        });
        var (request, checker) = await AskAsync();
        Assert.Equal(HttpStatusCode.OK, (await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, checker)).Status);
        var waiting = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Base}/{waiting}/start", null, Ct)).Status);
        await _rig.RunJobsAsync(Ct);
        Assert.Equal("failed", await _rig.ScalarAsync<string>("select status from itg.portable_exports", Ct));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from doc.files where owner_type = 'itg.portable_exports' and storage_key <> 'purged'", Ct));
    }

    private sealed class StoppingStore(IFileStore inner, int after) : IFileStore
    {
        private int _puts;

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _puts) > after ? throw new OperationCanceledException() : inner.PutAsync(key, content, cancellationToken);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => inner.GetAsync(key, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => inner.ExistsAsync(key, cancellationToken);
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
