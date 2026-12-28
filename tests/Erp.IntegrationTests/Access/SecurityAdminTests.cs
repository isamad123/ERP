using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Slice S1.74a (CR-164): the security dashboard (FR-ADM-SEC-01), administrators' field classes with their floor (FR-ADM-SEC-05, R-1266), the export controls with
/// their floor (FR-ADM-SEC-07, R-1266) and the privacy tools of S1.53a (FR-ADM-SEC-06, R-1267). Each test runs on a customer of its own through the real API and
/// access engine.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SecurityAdminTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Dashboard = [SecurityAdminPermissions.DashboardRead];
    private static readonly string[] ReadLocations = ["org.locations.read"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_ADM_SEC_01_the_dashboard_counts_failures_coverage_and_stale_accounts_and_shows_events_only_to_their_readers()
    {
        var code = await _h.ProvisionAsync("sd", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        using (var anonymous = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(code)))
        {
            for (var i = 0; i < 2; i++)
            {
                using var refused = await anonymous.PostAsJsonAsync("/api/iam/auth/sign-in", new { login = "ghost-" + code, password = "wrong " + i }, Ct);
                Assert.False(refused.IsSuccessStatusCode);
            }
        }

        var answer = await _h.GetAsync(admin, "/api/iam/security-dashboard", Ct, code);
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        var d = answer.Json;
        Assert.True(d.GetProperty("failedSignIns").GetProperty("lastDay").GetInt64() >= 2, answer.Body);
        Assert.True(d.GetProperty("failedSignIns").GetProperty("lastWeek").GetInt64() >= d.GetProperty("failedSignIns").GetProperty("lastDay").GetInt64());
        var mfa = d.GetProperty("mfa");
        Assert.True(mfa.GetProperty("activeUsers").GetInt64() >= 1);
        Assert.True(mfa.GetProperty("privilegedUsers").GetInt64() >= 1, answer.Body); // the tenant admin holds sensitive permissions
        Assert.True(mfa.GetProperty("privilegedWithoutMfa").GetInt64() <= mfa.GetProperty("privilegedUsers").GetInt64());
        Assert.True(d.GetProperty("staleAccounts").GetInt64() >= 1); // a user never signed in counts as stale
        Assert.False(string.IsNullOrEmpty(d.GetProperty("licence").GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.Array, d.GetProperty("recentEvents").ValueKind);
        Assert.Contains("iam.sign_in_failed", answer.Body, StringComparison.Ordinal);

        // Dashboard permission alone: the counts, but no event list.
        var role = await _h.RoleAsync(Ct, Dashboard, code: code);
        var viewer = await _h.UserAsync(Ct, code);
        await _h.AssignAsync(viewer, role, null, _h.Today.AddDays(-1), null, Ct, code);
        var limited = await _h.GetAsync(viewer, "/api/iam/security-dashboard", Ct, code);
        Assert.Equal(HttpStatusCode.OK, limited.Status);
        Assert.Equal(JsonValueKind.Null, limited.Json.GetProperty("recentEvents").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, code), "/api/iam/security-dashboard", Ct, code)).Status);
    }

    [Fact]
    public async Task FR_ADM_SEC_05_a_class_an_admin_gives_a_field_masks_it_for_the_class_rule_logs_views_and_ends_only_through_a_second_person()
    {
        var code = await _h.ProvisionAsync("sc", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var checker = await _h.UserAsync(Ct, code, "tenant_admin");
        var company = await ScalarAsync<Guid>(code, "select id from org.companies order by created_at limit 1");
        var branch = await ScalarAsync<Guid>(code, "select id from org.branches where company_id = $1 order by created_at limit 1", company);
        var created = await _h.PostAsync(admin, "/api/org/locations", new { companyId = company, branchId = branch, code = "SITE1", nameI18n = new { en = "Site" }, address = new { line1 = "1 Mall Road" }, regionCode = "PB", timeZone = "Asia/Karachi" }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var location = created.Json.GetProperty("id").GetGuid();

        // A role that hides personal fields, and a role that sees them.
        var masked = await _h.RoleAsync(Ct, ReadLocations, [("org.locations", "all")], [("org.locations", "class:personal", "hidden")], code: code);
        var reader = await _h.UserAsync(Ct, code);
        await _h.AssignAsync(reader, masked, null, _h.Today.AddDays(-1), null, Ct, code);
        Assert.Contains("\"regionCode\":\"PB\"", (await _h.GetAsync(reader, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);

        var given = await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "region_code", fieldClass = "personal", reason = "regions identify people here" }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, given.Status);
        var id = given.Json.GetProperty("id").GetGuid();

        // At once: the class rule hides the field, and a viewer who sees it unmasked is in the access log.
        Assert.DoesNotContain("\"PB\"", (await _h.GetAsync(reader, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);
        var before = await ScalarAsync<long>(code, "select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'org.locations'", admin);
        Assert.Contains("\"regionCode\":\"PB\"", (await _h.GetAsync(admin, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);
        Assert.Equal(before + 1, await ScalarAsync<long>(code, "select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'org.locations' and 'region_code' = any(fields)", admin));
        // An export of the field now needs a reason (its class is sensitive).
        var check = await _h.PostAsync(admin, "/api/itg/exports/check", new { source = "org.locations", format = "csv", companyId = company, columns = new[] { new { field = "regionCode", label = "Region" } } }, Ct, code);
        Assert.Equal(HttpStatusCode.OK, check.Status);
        Assert.True(check.Json.GetProperty("reasonRequired").GetBoolean(), check.Body);

        // Floor: a class is only added or raised from personal to restricted; never lowered, never made salary from personal, never given twice.
        Assert.Contains("errors.field_classes.not_tighter", (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "hrm.tax_declaration_lines", fieldKey = "declared_amount", fieldClass = "personal", reason = "x" }, Ct, code)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.field_classes.not_tighter", (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "hrm.change_requests", fieldKey = "proposed", fieldClass = "salary", reason = "x" }, Ct, code)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "hrm.change_requests", fieldKey = "proposed", fieldClass = "restricted", reason = "requests hold identity numbers" }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "region_code", fieldClass = "restricted", reason = "x" }, Ct, code)).Status);
        Assert.Contains("errors.field_classes.field_unknown", (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "nothing", fieldClass = "personal", reason = "x" }, Ct, code)).Body, StringComparison.Ordinal);
        // Review S1.74a1 M2: a custom field's class could not reach the access log or the export approval, so it is refused rather than stored and ignored.
        Assert.Contains("errors.field_classes.custom_not_supported", (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "custom.anything", fieldClass = "personal", reason = "x" }, Ct, code)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "time_zone", fieldClass = "personal", reason = "x" }, Ct, code)).Status);

        // Ending loosens: it waits for a second person; the person who asked cannot approve it; the class holds until approved.
        var end = await _h.PostAsync(admin, $"/api/cfg/field-classifications/{id}/end", new { reason = "no longer needed" }, Ct, code);
        Assert.Equal(HttpStatusCode.Accepted, end.Status);
        var request = end.Json.GetProperty("requestId").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct, code)).Status);
        Assert.DoesNotContain("\"PB\"", (await _h.GetAsync(reader, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, code)).Status);
        Assert.Contains("\"regionCode\":\"PB\"", (await _h.GetAsync(reader, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);

        // The rows are never deleted or changed, whoever asks; the history is in the change log.
        await using (var c = await fx.OpenTenantAsync(code, Kernel.Infrastructure.ControlPlane.TenantLogins.ReadWrite, Ct))
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "delete from cfg.field_classifications where id = $1", Ct, id));
            Assert.Equal("ck_field_classifications_fixed", refused.ConstraintName);
            await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "update cfg.field_classifications set field_class = 'restricted' where id = $1", Ct, id));
        }

        Assert.Equal(2L, await ScalarAsync<long>(code, "select count(*) from aud.change_log where entity_type = 'cfg.field_classifications' and entity_id = $1", id));
        var list = await _h.GetAsync(admin, "/api/cfg/field-classifications", Ct, code);
        Assert.Contains("\"designClass\":\"personal\"", list.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_SEC_07_a_listed_export_type_always_needs_approval_and_the_watermark_goes_off_only_through_a_second_person()
    {
        var code = await _h.ProvisionAsync("se", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var company = await ScalarAsync<Guid>(code, "select id from org.companies order by created_at limit 1");
        object Body() => new { source = "org.branches", format = "csv", companyId = company, columns = new[] { new { field = "code", label = "Code" } } };
        Assert.False((await _h.PostAsync(admin, "/api/itg/exports/check", Body(), Ct, code)).Json.GetProperty("needsApproval").GetBoolean());

        // Tightening is immediate: the type list takes effect at once, whatever the global switch (off by default).
        await SetAsync(code, KernelSettingKeys.ItgExportApprovalTypes, "[\"org.branches\"]");
        Assert.True((await _h.PostAsync(admin, "/api/itg/exports/check", Body(), Ct, code)).Json.GetProperty("needsApproval").GetBoolean());
        var started = await _h.PostAsync(admin, "/api/itg/exports", Body(), Ct, code);
        Assert.Equal(HttpStatusCode.Accepted, started.Status);
        Assert.Equal("awaiting_approval", started.Json.GetProperty("status").GetString());

        // Loosening: the watermark setting needs approval to change (the settings service holds it for a second person).
        await using var owner = await _h.OwnerAsync(code, Ct);
        Assert.True(await AccessHarness.ScalarAsync<bool>(owner, "select requires_approval from cfg.settings where key = $1", Ct, KernelSettingKeys.ItgExportWatermark));
        Assert.Equal("true", await AccessHarness.ScalarAsync<string>(owner, "select default_value::text from cfg.settings where key = $1", Ct, KernelSettingKeys.ItgExportWatermark));
        Task<Identity.Answer> OffAsync() => _h.PutAsync(admin, $"/api/cfg/settings/{KernelSettingKeys.ItgExportWatermark}", new { layer = "tenant", value = false, reason = "test" }, Ct, code);
        var alone = await OffAsync();
        Assert.Equal((HttpStatusCode.BadRequest, "errors.maker_checker.nobody_else"), (alone.Status, alone.Text("title"))); // S1.94, R-2980: nobody could decide it yet
        await _h.UserAsync(Ct, code, "tenant_admin");
        var change = await OffAsync();
        Assert.Equal(HttpStatusCode.Accepted, change.Status);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from cfg.setting_values where setting_key = $1", Ct, KernelSettingKeys.ItgExportWatermark));
    }

    [Fact]
    public void FR_ADM_SEC_07_without_a_watermark_the_file_starts_with_the_headers()
    {
        var csv = System.Text.Encoding.UTF8.GetString(Kernel.Infrastructure.Itg.ExportWriters.Csv(null, ["Code"], [[new Kernel.Infrastructure.Itg.ExportCell("B1", false)]])).TrimStart('﻿');
        Assert.Equal("Code", csv.Split("\r\n")[0].Trim('"'));
        var marked = System.Text.Encoding.UTF8.GetString(Kernel.Infrastructure.Itg.ExportWriters.Csv("Made by A", ["Code"], [[new Kernel.Infrastructure.Itg.ExportCell("B1", false)]])).TrimStart('﻿');
        Assert.Equal("Made by A", marked.Split("\r\n")[0].Trim('"'));
        Assert.NotEmpty(Kernel.Infrastructure.Itg.ExportWriters.Xlsx(null, ["Code"], [[new Kernel.Infrastructure.Itg.ExportCell("B1", false)]]));
    }

    [Fact]
    public async Task FR_ADM_SEC_06_privacy_requests_have_a_case_record_an_audit_trail_and_a_route_that_locates_a_persons_data()
    {
        // Covered by S1.53a (R-1267): the case record is hrm.privacy_requests, the preview locates the person's data across every module's categories, and
        // erasure respects retention and legal hold (tests/Erp.IntegrationTests/Privacy/PrivacyTests.cs). Here: the pieces an administrator uses exist and are audited.
        var code = await _h.ProvisionAsync("sp", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin", "hr_admin");
        var categories = await _h.GetAsync(admin, "/api/hrm/privacy/categories", Ct, code);
        Assert.True(categories.Status == HttpStatusCode.OK, categories.Body);
        // The case record is an audited table of its own: every request and its completion is in the change log.
        Assert.True(await ScalarAsync<bool>(code, "select exists (select 1 from information_schema.tables where table_schema = 'hrm' and table_name = 'privacy_requests')"));
        Assert.Contains(Hrm.Infrastructure.Generated.HrmAuditCatalog.All, t => t.Table == "hrm.privacy_requests" && t.Audited);
    }

    [Fact]
    public async Task FR_ADM_SEC_04_the_keys_page_shows_versions_dates_and_due_rotations_and_never_key_material()
    {
        var code = await _h.ProvisionAsync("sk", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var page = await _h.GetAsync(admin, "/api/iam/keys", Ct, code);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var keys = page.Json.GetProperty("keys").EnumerateArray().ToDictionary(k => k.GetProperty("purpose").GetString()!);
        Assert.Equal("v1", keys["field_values"].GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.String, keys["field_values"].GetProperty("since").ValueKind);
        Assert.Equal(JsonValueKind.String, keys["field_values"].GetProperty("rotationDue").ValueKind);
        Assert.Equal("operator", keys["files"].GetProperty("rotatedBy").GetString());
        Assert.False(string.IsNullOrEmpty(keys["sign_in_tokens"].GetProperty("version").GetString())); // the current key id (tk-yyyyMMddHHmmss when made by auth-key rotate)
        Assert.Equal("not_rotated", keys["audit_person_keys"].GetProperty("rotatedBy").GetString());
        Assert.Equal(365, page.Json.GetProperty("rotationDays").GetInt32());

        // No key material: the customer's field key and the signing key's private part never appear in the answer.
        var fieldKey = await fx.Secrets.GetAsync(Kernel.Infrastructure.Identity.TenantFieldKeys.Reference(code), Ct);
        Assert.DoesNotContain(fieldKey!, page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", page.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, code), "/api/iam/keys", Ct, code)).Status);
    }

    [Fact]
    public async Task FR_ADM_ROL_05_the_viewer_says_whether_a_user_may_read_a_record_and_which_role_scope_and_field_rule_decide_it()
    {
        var code = await _h.ProvisionAsync("sx", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var company = await ScalarAsync<Guid>(code, "select id from org.companies order by created_at limit 1");
        var branch = await ScalarAsync<Guid>(code, "select id from org.branches where company_id = $1 order by created_at limit 1", company);
        var created = await _h.PostAsync(admin, "/api/org/locations", new { companyId = company, branchId = branch, code = "SITE9", nameI18n = new { en = "Site" }, address = new { line1 = "2 Mall Road" }, regionCode = "SD", timeZone = "Asia/Karachi" }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var location = created.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "region_code", fieldClass = "personal", reason = "test" }, Ct, code)).Status);

        // The user holds two roles: one with no scope on locations (reaches no record) and one with every location but personal fields hidden.
        var noScope = await _h.RoleAsync(Ct, ReadLocations, code: code);
        var hidden = await _h.RoleAsync(Ct, ReadLocations, [("org.locations", "all")], [("org.locations", "class:personal", "hidden")], code: code);
        var user = await _h.UserAsync(Ct, code);
        await _h.AssignAsync(user, noScope, null, _h.Today.AddDays(-1), null, Ct, code);
        await _h.AssignAsync(user, hidden, null, _h.Today.AddDays(-1), null, Ct, code);

        var answer = await _h.GetAsync(admin, $"/api/iam/access-explain?userId={user}&permission=org.locations.read&recordId={location}&field=region_code", Ct, code);
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        var a = answer.Json;
        Assert.True(a.GetProperty("allowed").GetBoolean(), answer.Body);
        Assert.Equal("personal", a.GetProperty("fieldClass").GetString());
        Assert.Equal("hidden", a.GetProperty("fieldLevel").GetString());
        var roles = a.GetProperty("roles").EnumerateArray().ToDictionary(r => r.GetProperty("roleId").GetGuid());
        Assert.False(roles[noScope].GetProperty("reachesRecord").GetBoolean());
        Assert.Equal(JsonValueKind.Null, roles[noScope].GetProperty("scope").ValueKind);
        Assert.True(roles[hidden].GetProperty("reachesRecord").GetBoolean());
        Assert.Equal("all", roles[hidden].GetProperty("scope").GetString());
        Assert.Equal("class:personal", roles[hidden].GetProperty("fieldRule").GetString());
        Assert.Equal("direct", roles[hidden].GetProperty("source").GetString());

        // The engine agrees: the user reads the record without the field.
        Assert.DoesNotContain("\"SD\"", (await _h.GetAsync(user, $"/api/org/locations/{location}", Ct, code)).Body, StringComparison.Ordinal);

        // An action no role holds is refused; without the explain permission the viewer is refused; an unknown record is not found.
        Assert.False((await _h.GetAsync(admin, $"/api/iam/access-explain?userId={user}&permission=org.locations.update&recordId={location}", Ct, code)).Json.GetProperty("allowed").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(user, $"/api/iam/access-explain?userId={user}&permission=org.locations.read", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, $"/api/iam/access-explain?userId={user}&permission=org.locations.read&recordId={Guid.CreateVersion7()}", Ct, code)).Status);

        // Review S1.98 M2 (R-3021): the roles of an account that is switched off are told, and that it is not active.
        Assert.True(a.GetProperty("accountActive").GetBoolean());
        await using (var owner = await _h.OwnerAsync(code, Ct))
        {
            await AccessHarness.ExecAsync(owner, "update iam.users set status = 'disabled' where id = $1", Ct, user);
        }

        Assert.False((await _h.GetAsync(admin, $"/api/iam/access-explain?userId={user}&permission=org.locations.read", Ct, code)).Json.GetProperty("accountActive").GetBoolean());

        // What the server would really do with the field: reading only, or changing it as well for a role with the right to update.
        var writer = await _h.RoleAsync(Ct, ["org.locations.read", "org.locations.update"], [("org.locations", "all")], code: code);
        var editor = await _h.UserAsync(Ct, code);
        await _h.AssignAsync(editor, writer, null, _h.Today.AddDays(-1), null, Ct, code);
        foreach (var (who, changes) in new[] { (user, false), (editor, true) })
        {
            var field = (await _h.GetAsync(admin, $"/api/iam/access-explain?userId={who}&permission=org.locations.read&recordId={location}&field=time_zone", Ct, code)).Json;
            Assert.Equal((true, changes), (field.GetProperty("allowed").GetBoolean(), field.GetProperty("changesField").GetBoolean()));
        }


        // A viewer who may explain but cannot read the record learns nothing about it.
        var explainOnly = await _h.RoleAsync(Ct, [SecurityAdminPermissions.AccessExplain], code: code);
        var auditor = await _h.UserAsync(Ct, code);
        await _h.AssignAsync(auditor, explainOnly, null, _h.Today.AddDays(-1), null, Ct, code);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(auditor, $"/api/iam/access-explain?userId={user}&permission=org.locations.read&recordId={location}", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(auditor, $"/api/iam/access-explain?userId={user}&permission=org.locations.read", Ct, code)).Status);
    }

    /// <summary>What belongs to the whole customer answers only to a right for all companies; the access viewer answers about people whose roles stay in the companies its own right covers.</summary>
    [Fact]
    public async Task S198_FR_KRN_IAM_12_FR_KRN_AUD_02_FR_ADM_ROL_05_the_security_pages_ask_the_right_for_all_companies()
    {
        string[] rights = ["aud.access_log.view", "aud.security_events.view", "aud.verify", SecurityAdminPermissions.DashboardRead, SecurityAdminPermissions.AlertsRead, SecurityAdminPermissions.AlertsManage,
            SecurityAdminPermissions.ClassificationsRead, SecurityAdminPermissions.ClassificationsManage, SecurityAdminPermissions.AccessExplain];
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var (one, all, here, there, everywhere) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct), await _h.UserAsync(Ct), await _h.UserAsync(Ct), await _h.UserAsync(Ct));
        await _h.GiveAsync(one, mine, Ct, rights);
        await _h.GiveAsync(all, null, Ct, rights);
        await _h.GiveAsync(here, mine, Ct, ReadLocations);
        await _h.GiveAsync(there, other, Ct, ReadLocations);
        await _h.GiveAsync(everywhere, null, Ct, ReadLocations);

        foreach (var path in new[] { "/api/aud/access-log", "/api/aud/security-events", "/api/aud/archives", "/api/iam/security-dashboard", "/api/iam/security-alert-rules", "/api/cfg/field-classifications" })
        {
            Assert.True((HttpStatusCode.Forbidden, HttpStatusCode.OK) == ((await _h.GetAsync(one, path, Ct)).Status, (await _h.GetAsync(all, path, Ct)).Status), path);
        }

        var today = _h.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(one, "/api/aud/verify", new { from = today, to = today }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(all, "/api/aud/verify", new { from = today, to = today }, Ct)).Status);
        object rule = new { code = "one", name = "One", kind = SecurityAlertKinds.LicenceChange, recipientUserIds = new[] { one } };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(one, "/api/iam/security-alert-rules", rule, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(one, "/api/cfg/field-classifications", new { resource = "org.locations", fieldKey = "region_code", fieldClass = "personal", reason = "test" }, Ct)).Status);

        async Task<HttpStatusCode> AskAsync(Guid viewer, Guid about) => (await _h.GetAsync(viewer, $"/api/iam/access-explain?userId={about}&permission=org.locations.read", Ct)).Status;
        Assert.Equal(HttpStatusCode.OK, await AskAsync(one, here));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(one, there));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(one, everywhere));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(all, there));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(all, everywhere));

        // The right of one role is not widened by the company of another.
        await _h.GiveAsync(one, other, Ct, ReadLocations);
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(one, there));
    }

    // ------------------------------------------------------------------ support

    private async Task<T> ScalarAsync<T>(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<T>(c, sql, Ct, values);
    }

    private async Task SetAsync(string code, string key, string json)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(c, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, 'tenant', null, $2::jsonb, now(), $3, now(), $3)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, key, json, BaselineSeed.SystemUserId);
    }
}
