#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Tenancy.Isolation;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// The three ready-made roles that are given to named people or accounts and are part of no other role (part G1 of Release 1, CR-231): Employee-relations Officer and Employee-relations Auditor
/// (R-3258, R-3268) and the account of a check-in screen (R-3269). Each through the real API pipeline, the real access engine and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class NamedPeopleRoleTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Cases = "/api/hrm/cases";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task GiveAsync(Guid user, string role, Guid? company = null) => await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct), company, _h.Today.AddDays(-1), null, Ct);

    private async Task<List<string>> HeldAsync(string role) =>
        [.. (await _h.ScalarAsync<string>("select string_agg(p.code, ' ' order by p.code) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1", Ct, await _h.RoleIdAsync(role, Ct)))!.Split(' ')];

    // ------------------------------------------------------------------ a check-in screen

    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-03")]
    [Trait("Requirement", "FR-HRM-ATT-01")]
    public async Task X3_R_3269_FR_ADM_ROL_03_the_shared_screens_belong_to_their_own_role_and_an_upgrade_takes_them_from_an_untouched_hr_admin_and_names_an_edited_one()
    {
        string[] rights = ["hrm.attendance.kiosk", "hrm.attendance.qr_display"];
        const string Held = "select count(*) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code = any($2)";
        var code = await _h.ProvisionAsync("kio", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        var role = await _h.RoleIdAsync("hr_admin", Ct, code);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, role, rights));
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, await _h.RoleIdAsync("attendance_screen", Ct, code), rights));

        Task GiveAsync() => AccessHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2) on conflict do nothing", Ct, role, rights);
        await GiveAsync();
        var upgrade = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal(2, upgrade.GrantsRevoked);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, role, rights));

        await GiveAsync();
        await AccessHarness.ExecAsync(owner, "update iam.roles set updated_by = $2 where id = $1", Ct, role, await _h.UserAsync(Ct, code, "tenant_admin"));
        var edited = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal(0, edited.GrantsRevoked);
        Assert.Contains("hr_admin holds " + string.Join(", ", rights), edited.RolesHoldingExcluded);
    }

    /// <summary>What every signed-in account is answered, whatever its role: how the program itself starts.</summary>
    private static readonly string[] StartsTheProgram = ["/api/kernel/capabilities", "/api/kernel/labels", "/api/kernel/me", "/api/kernel/menu", "/api/kernel/texts"];

    /// <summary>Lists of one's own things that answer everybody and hold nothing for an account that is no employee and on no team.</summary>
    private static readonly string[] OwnAndEmpty = ["/api/hrm/cases", "/api/hrm/me/employments", "/api/hrm/my/case-invitations", "/api/hrm/my/tasks", "/api/hrm/my/tax-certificates"];

    /// <summary>Names the pages of the portal ask for: which functions a company switched on and the kinds of request there are, nobody's data.</summary>
    private static readonly string[] WordsOfThePortal = ["/api/hrm/me/date-display", "/api/hrm/me/functions", "/api/hrm/me/service-kinds"];

    [Fact]
    [Trait("Requirement", "FR-HRM-ATT-01")]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    public async Task FR_HRM_ATT_01_ROL_01_the_account_of_a_check_in_screen_opens_the_two_screens_and_nothing_else()
    {
        Assert.Equal(["hrm.attendance.kiosk", "hrm.attendance.qr_display", "iam.self.shared_screen"], await HeldAsync("attendance_screen"));
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var screen = await _h.UserAsync(Ct);
        await GiveAsync(screen, "attendance_screen", org.Company);
        var place = (Guid)(await _h.RowAsync("org.locations", org.Company, new Dictionary<string, object?> { ["is_active"] = true }, Ct))["id"]!;

        // The gate screen finds the places of its company, with their names and nothing more, and shows the code; the kiosk takes a badge number.
        var places = await _h.GetAsync(screen, $"/api/hrm/attendance/qr-locations?companyId={org.Company}", Ct);
        Assert.True(places.Status == HttpStatusCode.OK, places.Body);
        var shown = places.Json.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("id").GetGuid() == place);
        Assert.Equal(["code", "id", "nameI18n"], shown.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(screen, $"/api/hrm/attendance/qr-code?companyId={org.Company}&locationId={place}", Ct)).Status);
        var punch = await _h.PostAsync(screen, "/api/hrm/attendance/kiosk/punch", new { companyId = org.Company, badgeNo = "NOBODY", direction = "in", idempotencyKey = Guid.NewGuid().ToString("N") }, Ct);
        Assert.Equal((HttpStatusCode.NotFound, "errors.hrm.attendance.badge_unknown"), (punch.Status, punch.Text("title")));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(screen, $"/api/hrm/attendance/qr-locations?companyId={other.Company}", Ct)).Status);

        // Its menu holds the two screens; every list and page of the server refuses it, but for what any signed-in account is told.
        var answered = new System.Collections.Concurrent.ConcurrentBag<string>();
        var asked = EndpointInventory.All.Where(e => e.Method == "GET" && !e.Pattern.Contains('{', StringComparison.Ordinal) && !e.Anonymous && e.PlatformKind is null).Select(e => e.Pattern).ToList();
        await Parallel.ForEachAsync(asked, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = Ct }, async (pattern, ct) =>
        {
            if ((int)(await _h.GetAsync(screen, pattern + $"?companyId={org.Company}&limit=1", ct)).Status < 300)
            {
                answered.Add(pattern);
            }
        });

        Assert.True(asked.Count > 400, $"only {asked.Count} addresses were asked");
        string[] expected = [.. StartsTheProgram, .. OwnAndEmpty, .. WordsOfThePortal, "/api/hrm/attendance/qr-locations", "/api/hrm/attendance/kiosk"];
        Assert.True(answered.ToHashSet(StringComparer.Ordinal).SetEquals(expected), "answers now: " + string.Join(' ', answered.Except(expected).Order(StringComparer.Ordinal)) + "; no longer: " + string.Join(' ', expected.Except(answered).Order(StringComparer.Ordinal)));
        foreach (var path in OwnAndEmpty)
        {
            var own = (await _h.GetAsync(screen, path, Ct)).Json;
            Assert.Equal(0, (own.ValueKind == JsonValueKind.Array ? own : own.GetProperty("items")).GetArrayLength());
        }

        await _h.ExecAsync("update org.companies set is_active = true where id = $1", Ct, org.Company); // the harness leaves the flag off
        var me = (await _h.GetAsync(screen, "/api/kernel/me", Ct)).Json;
        Assert.Equal(org.Company, Assert.Single(me.GetProperty("companies").EnumerateArray()).GetProperty("id").GetGuid());
    }

    // ------------------------------------------------------------------ employee-relations cases

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "FR-HRM-ERL-02")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_ERL_01_ERL_02_a_customer_starts_its_first_case_with_ready_made_roles_and_the_team_stays_the_only_way_into_it()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, officer) = await org.HireAsync("employee");
        var (_, auditor) = await org.HireAsync("employee");
        var (_, colleague) = await org.HireAsync("employee");
        var (respondent, party) = await org.HireAsync("employee");
        var admins = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));

        // Administrators who hold no right for cases give both roles, each with a second administrator (CR-210).
        foreach (var (person, role) in new[] { (officer, "case_officer"), (auditor, "case_auditor") })
        {
            var asked = await _h.PostAsync(admins.Item1, "/api/iam/user-roles", new { userId = person, roleId = await _h.RoleIdAsync(role, Ct), companyId = org.Company, reason = "cases" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(person, $"/api/hrm/case-types/openable?companyId={org.Company}", Ct)).Status);
            var approved = await _h.PostAsync(admins.Item2, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "checked" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        // The officer finds people by name without any right to the employee records, sets up a kind of case and opens one.
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, respondent);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(officer, "/api/hrm/employments", Ct)).Status); // their own, as every employee
        Assert.DoesNotContain(respondent.ToString(), (await _h.GetAsync(officer, "/api/hrm/employments?limit=200", Ct)).Body, StringComparison.Ordinal);
        var found = Assert.Single((await _h.GetAsync(officer, $"/api/hrm/case-people?companyId={org.Company}&search={number}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(respondent, found.GetProperty("employmentId").GetGuid());
        Assert.Equal(["current", "employeeNo", "employmentId", "name", "userId"], found.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var made = await _h.PostAsync(officer, "/api/hrm/case-types", TypeOf(org.Company, officer), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var opened = await _h.PostAsync(officer, Cases, new { companyId = org.Company, typeId = made.Json.GetProperty("id").GetGuid(), respondentEmploymentId = respondent, summary = "First case", declareNoConflict = true }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        var id = opened.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(officer, $"{Cases}/{id}", Ct)).Status);

        // The auditor reads it with a purpose and changes nothing; the party, HR and another officer do not learn that it exists.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(auditor, $"{Cases}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(auditor, $"{Cases}/{id}?purpose=yearly", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(auditor, $"{Cases}/{id}/notes", new { kind = "note", text = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(auditor, "/api/hrm/case-types", TypeOf(org.Company, auditor), Ct)).Status);
        await GiveAsync(colleague, "case_officer", org.Company);
        await GiveAsync(party, "case_auditor", org.Company);
        foreach (var outsider in new[] { colleague, org.Approver, admins.Item1 })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, $"{Cases}/{id}", Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(party, $"{Cases}/{id}?purpose=yearly", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    [Trait("Requirement", "FR-HRM-ERL-03")]
    public async Task FR_HRM_ERL_01_ERL_03_only_who_runs_cases_finds_people_for_them_and_only_in_their_company()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, officer) = await org.HireAsync("employee");
        var (ownEmployment, owner) = await org.HireAsync("employee"); // no right for cases: takes one over as its owner
        var (left, _) = await org.HireAsync("employee");
        await GiveAsync(officer, "case_officer", org.Company);
        string People(Guid company, string search, bool team = false) => $"/api/hrm/case-people?companyId={company}&search={Uri.EscapeDataString(search)}&team={(team ? "true" : "false")}";
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, left);

        // Refused: another company, HR, the auditor of cases, an ordinary employee. Nothing for one letter, nor for a wildcard typed as a name.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(officer, People(other.Company, number!), Ct)).Status);
        var (_, auditor) = await org.HireAsync("employee");
        await GiveAsync(auditor, "case_auditor", org.Company);
        foreach (var refused in new[] { org.Approver, auditor, owner })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(refused, People(org.Company, number!), Ct)).Status);
        }

        foreach (var nothing in new[] { "a", "%%", "__" })
        {
            Assert.Empty((await _h.GetAsync(officer, People(org.Company, nothing), Ct)).Json.GetProperty("items").EnumerateArray());
        }

        // Somebody who left can be a party and never a member; a member needs a sign-in, which the answer names only for the team.
        var asMember = Assert.Single((await _h.GetAsync(officer, People(org.Company, number!, team: true), Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.String, asMember.GetProperty("userId").ValueKind);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where id = $1", Ct, left, _h.Today.AddDays(-1));
        Assert.Empty((await _h.GetAsync(officer, People(org.Company, number!, team: true), Ct)).Json.GetProperty("items").EnumerateArray());
        var asParty = Assert.Single((await _h.GetAsync(officer, People(org.Company, number!), Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal((false, JsonValueKind.Null), (asParty.GetProperty("current").GetBoolean(), asParty.GetProperty("userId").ValueKind));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and purpose = 'case_people'", Ct, officer) == 2); // the two searches that found somebody

        // The owner of a running case adds its team, whatever role they hold, and only while it runs.
        var type = (await _h.PostAsync(officer, "/api/hrm/case-types", TypeOf(org.Company, officer), Ct)).Json.GetProperty("id").GetGuid();
        var opened = await _h.PostAsync(officer, Cases, new { companyId = org.Company, typeId = type, summary = "Handed over", ownerUserId = owner }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        var id = opened.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(owner, People(org.Company, number!), Ct)).Status); // not yet declared
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(owner, $"{Cases}/{id}/declaration", new { noConflict = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(owner, People(org.Company, number!), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(owner, People(other.Company, number!), Ct)).Status);

        // Whoever turns out to be a party of the case is its owner no more, here as everywhere (R-1192, R-3614).
        Task RespondentAsync(Guid? who) => _h.ExecAsync($"alter table hrm.cases disable trigger user; update hrm.cases set respondent_employment_id = {(who is { } e ? $"'{e}'" : "null")} where id = '{id}'; alter table hrm.cases enable trigger user", Ct);
        await RespondentAsync(ownEmployment);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(owner, People(org.Company, number!), Ct)).Status);
        await RespondentAsync(null);
        var version = (await _h.GetAsync(owner, $"{Cases}/{id}", Ct)).Json.GetProperty("rowVersion").GetInt64();
        var withdrawn = await _h.PostAsync(owner, $"{Cases}/{id}/withdraw", new { reason = "Entered twice", rowVersion = version }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(owner, People(org.Company, number!), Ct)).Status);
    }

    private static object TypeOf(Guid company, Guid intake) => new
    {
        companyId = company, code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Conduct", ur = "طرز عمل" }, kind = "disciplinary", confidentiality = "restricted",
        stages = new object[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } }, new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true } },
        outcomes = new object[] { new { code = "warning", name = new { en = "Warning", ur = "تنبیہ" }, action = "warning" } }, routing = new { intake = new[] { intake } },
    };
}
