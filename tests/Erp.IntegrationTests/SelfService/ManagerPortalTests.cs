using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The manager portal, the HR and payroll workspaces, client availability and the cross-cutting checks of slice S1.26b (FR-HRM-SSP-02, -03, -10, FR-HRM-ROL-02, -04, -06, GHR-09, GHR-12, FR-XM-32)
/// through the real API, the real approval engine and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ManagerPortalTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Team = "/api/hrm/team";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Approver, Guid ManagerEmployment, Guid Manager, Guid Report, Guid ReportUser, Guid Stranger);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (report, reportUser) = await o.HireAsync("employee", managerEmployment);
        var (stranger, _) = await o.HireAsync("employee"); // not in the manager's team
        return new Rig(o, hr, approver, managerEmployment, manager, report, reportUser, stranger);
    }

    private async Task<Guid> TaskOfAsync(Guid instance) =>
        await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);

    [Fact]
    public async Task S126b_FR_HRM_SSP_02_a_manager_sees_only_their_own_team_never_themselves_and_an_employee_has_no_team()
    {
        var r = await SetUpAsync();
        var list = await _h.GetAsync(r.Manager, $"{Team}/members", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var ids = list.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Equal([r.Report], ids);
        Assert.Equal(1, list.Json.GetProperty("total").GetInt32());

        // HR's scope covers the company, so the stranger is there too; the employee holds no team permission (nor is their scope more than their own record).
        // Looked up by employee number: the shared test database holds every other test's employees, so the stranger need not be on the first page.
        var strangerNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Stranger);
        var hrIds = (await _h.GetAsync(r.Hr, $"{Team}/members?pageSize=100&search={Uri.EscapeDataString(strangerNo)}", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Contains(r.Stranger, hrIds);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ReportUser, $"{Team}/members", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ReportUser, $"{Team}/calendar", Ct)).Status);

        // Search by employee number and the page size is capped.
        var no = (await _h.GetAsync(r.Manager, $"{Team}/members?search=zzzz-none", Ct)).Json;
        Assert.Equal(0, no.GetProperty("total").GetInt32());
        Assert.Equal(100, (await _h.GetAsync(r.Manager, $"{Team}/members?pageSize=5000", Ct)).Json.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_02_the_team_calendar_shows_contract_ends_of_the_team_and_nothing_of_other_teams()
    {
        var r = await SetUpAsync();
        await _h.ExecAsync("update hrm.employments set expected_end_date = $2 where id = $1", Ct, r.Report, r.Org.Today.AddDays(10));
        await _h.ExecAsync("update hrm.employments set expected_end_date = $2 where id = $1", Ct, r.Stranger, r.Org.Today.AddDays(10));
        var calendar = await _h.GetAsync(r.Manager, $"{Team}/calendar", Ct);
        Assert.True(calendar.Status == HttpStatusCode.OK, calendar.Body);
        var ends = calendar.Json.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("kind").GetString() == "contract_end").Select(e => e.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Equal([r.Report], ends);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(r.Manager, $"{Team}/calendar?from=2030-02-10&to=2030-02-01", Ct)).Status);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_02_GHR_09_FR_XM_32_a_change_made_for_a_team_member_waits_even_for_a_direct_kind_records_the_manager_and_the_manager_never_approves_it()
    {
        var r = await SetUpAsync();
        var asked = await _h.PostAsync(r.Manager, $"{Team}/{r.Report}/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "03111234567", isPrimary = true } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        Assert.Equal("submitted", asked.Json.GetProperty("status").GetString());

        // The person's own record is untouched until a second person decides; the acting user is the manager, not the person.
        var profile = await _h.GetAsync(r.ReportUser, "/api/hrm/me/profile", Ct);
        Assert.Empty(profile.Json.GetProperty("contacts").EnumerateArray());
        var id = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(r.Manager, await _h.ScalarAsync<Guid>("select created_by from hrm.change_requests where id = $1", Ct, id));
        var listed = (await _h.GetAsync(r.Manager, $"{Team}/requests", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        Assert.Equal(r.Manager, listed.GetProperty("actedBy").GetGuid());

        // Neither the manager (who asked) nor the person (the subject) approves; HR does and the change applies.
        var task = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Manager, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.ReportUser, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Single((await _h.GetAsync(r.ReportUser, "/api/hrm/me/profile", Ct)).Json.GetProperty("contacts").EnumerateArray());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.change_requests' and entity_id = $1 and actor_user_id = $2", Ct, id, r.Manager) >= 1);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_02_GHR_09_a_manager_cannot_ask_for_someone_outside_their_scope_for_themselves_or_for_a_closed_kind()
    {
        var r = await SetUpAsync();
        var body = new { kind = "contact", proposed = new { kind = "mobile", value = "03221234567" } };
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.Manager, $"{Team}/{r.Stranger}/change-requests", body, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.Manager, $"{Team}/{r.Stranger}/service-requests", new { kind = "other" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.Manager, $"{Team}/{r.ManagerEmployment}/change-requests", body, Ct)).Status); // a direct-team scope never covers oneself
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin"); // a wide scope does: one's own record still goes through "my requests"
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(hrUser, $"{Team}/{hrEmployment}/change-requests", body, Ct)).Status);
        Assert.DoesNotContain(hrEmployment, (await _h.GetAsync(hrUser, $"{Team}/members?pageSize=100", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ReportUser, $"{Team}/{r.Report}/change-requests", body, Ct)).Status); // no permission
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Manager, $"{Team}/{r.Report}/change-requests", new { kind = "salary", proposed = new { value = "1" } }, Ct)).Status);
        var rules = await _h.GetAsync(r.Manager, $"{Team}/{r.Report}/change-rules", Ct);
        Assert.True(rules.Status == HttpStatusCode.OK, rules.Body);
        Assert.All(rules.Json.GetProperty("kinds").EnumerateArray().Where(k => k.GetProperty("mode").GetString() != "not_allowed"), k => Assert.Equal("approval", k.GetProperty("mode").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Manager, $"{Team}/{r.Stranger}/change-rules", Ct)).Status);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_02_GHR_09_a_service_request_made_for_a_team_member_goes_to_HRs_queue_with_the_manager_as_the_acting_user()
    {
        var r = await SetUpAsync();
        Assert.Contains("salary_certificate", (await _h.GetAsync(r.Manager, $"{Team}/service-kinds", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ReportUser, $"{Team}/service-kinds", Ct)).Status);
        var made = await _h.PostAsync(r.Manager, $"{Team}/{r.Report}/service-requests", new { kind = "salary_certificate", note = "Asked in a meeting" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(r.Manager, made.Json.GetProperty("actedBy").GetGuid());
        Assert.Equal(r.Manager, await _h.ScalarAsync<Guid>("select created_by from hrm.service_requests where id = $1", Ct, id));
        Assert.Equal(r.Report, await _h.ScalarAsync<Guid>("select employment_id from hrm.service_requests where id = $1", Ct, id));
        Assert.Contains(id.ToString(), (await _h.GetAsync(r.Hr, "/api/hrm/service-requests/queue", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), (await _h.GetAsync(r.ReportUser, "/api/hrm/me/service-requests", Ct)).Body, StringComparison.Ordinal);
        var listed = (await _h.GetAsync(r.Manager, $"{Team}/requests", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        Assert.Equal(r.Manager, listed.GetProperty("actedBy").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Manager, $"{Team}/{r.Report}/service-requests", new { kind = "pony" }, Ct)).Status);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_03_the_HR_workspace_lists_open_requests_contract_ends_and_probations_with_owner_due_date_and_quick_action_and_pages()
    {
        var r = await SetUpAsync();
        var asked = await _h.PostAsync(r.ReportUser, "/api/hrm/me/service-requests", new { kind = "address_proof", note = "For my landlord" }, Ct);
        Assert.Equal(HttpStatusCode.Created, asked.Status);
        await _h.ExecAsync("update hrm.employments set expected_end_date = $2 where id = $1", Ct, r.Report, r.Org.Today.AddDays(20));
        var answer = await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var items = answer.Json.GetProperty("items").EnumerateArray().ToList();
        // The first page of everything belongs to whatever is due first among the companies of all tests; a source asked for by itself shows its own.
        async Task<JsonElement> OfAsync(string source, string id) => (await _h.GetAsync(r.Hr, $"/api/hrm/workspaces/hr?source={source}&pageSize=50", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("source").GetString() == source && i.GetProperty("id").GetString() == id);
        var service = await OfAsync("service_requests", asked.Json.GetProperty("id").GetGuid().ToString());
        Assert.Equal("start", service.GetProperty("action").GetString());
        Assert.Equal("role:hr", service.GetProperty("owner").GetString());
        var contract = await OfAsync("contract_ends", r.Report.ToString());
        Assert.Equal(r.Org.Today.AddDays(20).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), contract.GetProperty("due").GetString());
        Assert.Contains(answer.Json.GetProperty("sources").EnumerateArray(), s => s.GetProperty("code").GetString() == "contract_ends" && s.GetProperty("total").GetInt32() >= 1);

        // Items come by due date, a page is at most 50 and a single source can be asked for.
        var dues = items.Where(i => i.GetProperty("due").ValueKind == JsonValueKind.String).Select(i => i.GetProperty("due").GetString()!).ToList();
        Assert.Equal(dues.Order(StringComparer.Ordinal).ToList(), dues);
        var one = await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr?source=contract_ends&pageSize=1", Ct);
        Assert.Equal(1, one.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(50, (await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr?pageSize=9999", Ct)).Json.GetProperty("pageSize").GetInt32());

        // The quick action is HR's existing service: start the request and it stays open for the next step.
        var started = await _h.PostAsync(r.Hr, $"/api/hrm/service-requests/{asked.Json.GetProperty("id").GetGuid()}/status", new { status = "in_progress", rowVersion = asked.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        var again = (await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr?source=service_requests", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == asked.Json.GetProperty("id").GetGuid().ToString());
        Assert.Equal("open", again.GetProperty("action").GetString());
    }

    [Fact]
    public async Task R2670_FR_KRN_IAM_12_FR_HRM_WSP_18_who_reads_every_company_and_handles_the_requests_of_another_one_sees_and_counts_none_of_this_ones()
    {
        var r = await SetUpAsync();
        var asked = await _h.PostAsync(r.ReportUser, "/api/hrm/me/service-requests", new { kind = "address_proof", note = "For my landlord" }, Ct);
        Assert.Equal(HttpStatusCode.Created, asked.Status);
        var id = asked.Json.GetProperty("id").GetGuid().ToString();
        var other = await _h.UserAsync(Ct, null, "auditor");
        await _h.GiveElsewhereAsync(other, "hr_admin", Ct);
        const string Queue = "/api/hrm/workspaces/hr?source=service_requests&pageSize=50";
        var queue = await _h.GetAsync(other, Queue, Ct);
        Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
        Assert.Equal(0, queue.Json.GetProperty("total").GetInt32());
        Assert.Equal(0, (await _h.GetAsync(other, "/api/hrm/workspaces/hr/workforce", Ct)).Json.GetProperty("requests").GetProperty("service").GetInt32());
        Assert.Contains(id, (await _h.GetAsync(r.Hr, Queue, Ct)).Body, StringComparison.Ordinal); // HR of every company works them
        Assert.True((await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr/workforce", Ct)).Json.GetProperty("requests").GetProperty("service").GetInt32() > 0);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_03_the_payroll_workspace_is_for_payroll_roles_and_shows_no_salary_amount()
    {
        var r = await SetUpAsync();
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var answer = await _h.GetAsync(officer, "/api/hrm/workspaces/payroll", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var text = answer.Body;
        foreach (var amount in new[] { "gross", "net", "total_", "totalGross", "totalNet", "salary", "amount" })
        {
            Assert.DoesNotContain(amount, text, StringComparison.OrdinalIgnoreCase);
        }

        // HR has no payroll workspace and payroll has no HR workspace; a line manager and an employee have neither.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.Hr, "/api/hrm/workspaces/payroll", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(officer, "/api/hrm/workspaces/hr", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.Manager, "/api/hrm/workspaces/hr", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ReportUser, "/api/hrm/workspaces/payroll", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, "/api/hrm/workspaces/finance", Ct)).Status);
    }

    [Fact]
    public async Task S126b_FR_HRM_SSP_10_every_function_is_on_for_the_web_by_default_and_a_customer_can_switch_one_off()
    {
        var r = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var all = (await _h.GetAsync(r.ReportUser, "/api/hrm/me/functions", Ct)).Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("code").GetString()!, i => i.GetProperty("web").GetBoolean());
        Assert.Equal(8, all.Count);
        Assert.All(all.Values, v => Assert.True(v));

        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.ssp.function.team.web", new { layer = "company", scopeId = r.Org.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, off.Body);
        var after = (await _h.GetAsync(r.Manager, "/api/hrm/me/functions", Ct)).Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("code").GetString()!, i => i.GetProperty("web").GetBoolean());
        Assert.False(after["team"]);
        Assert.True(after["profile"]);
    }

    [Fact]
    public async Task S126b_GHR_10_the_team_and_workspace_answers_are_small_a_page_is_bounded_and_a_tile_asks_for_one_item()
    {
        var r = await SetUpAsync();
        for (var i = 0; i < 5; i++)
        {
            await r.Org.HireAsync("employee", r.ManagerEmployment);
        }

        // Measured, not assumed: bytes per person in the team list, and the whole of a workspace tile.
        var members = await _h.GetAsync(r.Manager, $"{Team}/members?pageSize=25", Ct);
        var count = members.Json.GetProperty("items").GetArrayLength();
        Assert.Equal(6, count);
        var perPerson = System.Text.Encoding.UTF8.GetByteCount(members.Body) / count;
        Assert.True(perPerson < 600, $"{perPerson} bytes per person");
        Assert.True(25 * 600 < 16_000);

        var tile = await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr?pageSize=1", Ct);
        Assert.True(tile.Json.GetProperty("items").GetArrayLength() <= 1);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(tile.Body) < 2_500, $"tile {tile.Body.Length} bytes");
        var page = await _h.GetAsync(r.Hr, "/api/hrm/workspaces/hr?pageSize=50", Ct);
        Assert.True(page.Json.GetProperty("items").GetArrayLength() <= 50);
    }

    [Fact]
    public async Task S126b_FR_HRM_ROL_02_GHR_12_the_same_endpoint_with_the_same_token_gives_the_same_data_whatever_client_header_it_carries()
    {
        var r = await SetUpAsync();
        foreach (var path in new[] { "/api/hrm/me/profile", "/api/hrm/me/home", "/api/hrm/me/service-kinds", "/api/hrm/me/functions" })
        {
            var web = await _h.GetAsClientAsync(r.ReportUser, path, "web", Ct);
            var mobile = await _h.GetAsClientAsync(r.ReportUser, path, "mobile-android", Ct);
            var none = await _h.GetAsync(r.ReportUser, path, Ct);
            Assert.True(web.Status == HttpStatusCode.OK, path + web.Body);
            Assert.Equal(web.Body, mobile.Body);
            Assert.Equal(web.Body, none.Body);
        }

        foreach (var path in new[] { $"{Team}/members", $"{Team}/requests", "/api/hrm/workspaces/hr" })
        {
            var user = path.Contains("workspaces", StringComparison.Ordinal) ? r.Hr : r.Manager;
            Assert.Equal((await _h.GetAsClientAsync(user, path, "web", Ct)).Body, (await _h.GetAsClientAsync(user, path, "mobile-ios", Ct)).Body);
        }
    }

    [Fact]
    public async Task S126b_FR_HRM_ROL_06_a_system_administrator_has_no_personal_salary_or_team_data_by_default()
    {
        var r = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var path in new[] { "/api/hrm/persons", $"{Team}/members", $"{Team}/calendar", $"{Team}/requests", "/api/hrm/workspaces/hr", "/api/hrm/workspaces/payroll", "/api/hrm/service-requests/queue", $"/api/hrm/employments/{r.Report}/compensation" })
        {
            var answer = await _h.GetAsync(admin, path, Ct);
            Assert.True(answer.Status is HttpStatusCode.Forbidden, $"{path} gave {answer.Status}: {answer.Body}");
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(admin, $"{Team}/{r.Report}/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "1" } }, Ct)).Status);
    }
}
