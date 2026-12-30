#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Choices;

/// <summary>
/// What the forms choose from (gap part G2; R-3255, R-3256, R-3270 to R-3272) through the real API and PostgreSQL: anybody can be found among more than 200 employees and every department is reachable,
/// inside the caller's own data scope; the name lists a form reads ask the form's own right for that company and carry names, never more.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FormChoiceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Copies = 230;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Copies of one real employment with new keys and numbers, the last one a long way past the first 200.</summary>
    private async Task CloneAsync(Guid seed, string tag)
    {
        await _h.ExecAsync($"""
            insert into hrm.persons
            select r.* from hrm.persons t, generate_series(1, {Copies}) g,
                 lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object('id', md5('{tag}p' || g)::uuid, 'person_no', 'P{tag}' || g, 'first_name', 'Copy{tag}' || lpad(g::text, 4, '0'))) r
            where t.id = (select person_id from hrm.employments where id = '{seed}')
            """, Ct);
        await _h.ExecAsync($"""
            insert into hrm.employments
            select r.* from hrm.employments t, generate_series(1, {Copies}) g,
                 lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}e' || g)::uuid, 'person_id', md5('{tag}p' || g)::uuid,
                    'employee_no', '{tag}-' || lpad(g::text, 4, '0'), 'user_ref', null, 'previous_employment_id', null)) r
            where t.id = '{seed}'
            """, Ct);
        await _h.ExecAsync($"""
            insert into hrm.employment_assignments
            select r.* from hrm.employment_assignments t, generate_series(1, {Copies}) g,
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                    'manager_employment_id', null)) r
            where t.id = (select id from hrm.employment_assignments where employment_id = '{seed}' order by valid_from limit 1)
            """, Ct);
    }

    private async Task<List<JsonElement>> EveryAsync(Guid user, string path)
    {
        var all = new List<JsonElement>();
        string? after = null;
        do
        {
            var page = await _h.GetAsync(user, $"{path}&limit=200{(after is null ? "" : "&after=" + Uri.EscapeDataString(after))}", Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            all.AddRange(page.Json.GetProperty("items").EnumerateArray());
            after = page.Json.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (after is not null);
        return all;
    }

    /// <summary>The company's date (Asia/Karachi): from 19:00 UTC on it is a day ahead of the harness's own <c>Today</c>.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);

    [Fact]
    public async Task R_3255_FR_HRM_EMP_02_anybody_among_more_than_200_employees_is_found_and_only_inside_the_callers_scope()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var seed = (await org.HireAsync()).Employment;
        var manager = await org.HireAsync("line_manager");
        var report = await org.HireAsync(manager: manager.Employment);
        var tag = "Z" + Guid.NewGuid().ToString("N")[..6];
        await CloneAsync(seed, tag);

        // The last of them, by number and by name: the picker asks the server, which searches everybody in scope.
        var last = $"{tag}-{Copies:0000}";
        var byNumber = await _h.GetAsync(org.Hr, $"/api/hrm/employee-list?search={last}&limit=25&companyId={org.Company}", Ct);
        Assert.True(byNumber.Status == HttpStatusCode.OK, byNumber.Body);
        Assert.Equal(last, Assert.Single(byNumber.Json.GetProperty("items").EnumerateArray()).GetProperty("employeeNo").GetString());
        var byName = await _h.GetAsync(org.Hr, $"/api/hrm/employee-list?search=Copy{tag}{Copies:0000}&limit=25&companyId={org.Company}", Ct);
        Assert.Single(byName.Json.GetProperty("items").EnumerateArray());

        // A line manager searches the same words and finds nobody who is not theirs.
        var theirs = await _h.GetAsync(manager.User, $"/api/hrm/employee-list?search={last}&limit=25", Ct);
        Assert.True(theirs.Status == HttpStatusCode.OK, theirs.Body);
        Assert.Empty(theirs.Json.GetProperty("items").EnumerateArray());
        Assert.NotEqual(seed, report.Employment);
    }

    [Fact]
    public async Task R_3255_FR_HRM_EMP_02_every_department_beyond_the_first_200_is_reached_by_reading_the_next_page()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var tag = "U" + Guid.NewGuid().ToString("N")[..6];
        await _h.ExecAsync($"""
            insert into org.org_units
            select r.* from org.org_units t, generate_series(1, {Copies}) g,
                 lateral jsonb_populate_record(null::org.org_units, to_jsonb(t) || jsonb_build_object('id', md5('{tag}' || g)::uuid, 'code', '{tag}-' || lpad(g::text, 4, '0'), 'is_active', true)) r
            where t.id = '{org.Place.OrgUnit}'
            """, Ct);

        var path = $"/api/org/org-units?companyId={org.Company}&isActive=true&sort=code";
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["org.org_units.read"], [("*", "all")]), null, CompanyToday.AddDays(-1), null, Ct);
        var first = await _h.GetAsync(reader, path + "&limit=200", Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        Assert.Equal(200, first.Json.GetProperty("items").GetArrayLength());
        var codes = (await EveryAsync(reader, path)).Select(u => u.GetProperty("code").GetString()).ToList();
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.Contains($"{tag}-{Copies:0000}", codes);
    }

    [Fact]
    public async Task R_3256_the_names_a_form_chooses_from_ask_the_forms_right_for_that_company_and_give_names_only()
    {
        var company = await _h.CompanyAsync(Ct);
        var other = await _h.CompanyAsync(Ct);
        var role = await _h.RoleAsync(Ct, ["hrm.loan_types.create", "hrm.expense_categories.create", "hrm.pay_groups.create"], [("*", "all")]);
        var hr = await _h.UserAsync(Ct);
        await _h.AssignAsync(hr, role, company, CompanyToday.AddDays(-1), null, Ct);
        var nobody = await _h.UserAsync(Ct, null, "employee");
        await _h.RowAsync("org.company_bank_accounts", company, new Dictionary<string, object?> { ["company_id"] = company, ["account_title"] = "Salaries " + company }, Ct);

        foreach (var path in new[] { "/api/hrm/loan-types/choices", "/api/hrm/expense-categories/choices", "/api/hrm/pay-groups/bank-accounts" })
        {
            var mine = await _h.GetAsync(hr, $"{path}?companyId={company}", Ct);
            Assert.True(mine.Status == HttpStatusCode.OK, path + ": " + mine.Body);
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(hr, $"{path}?companyId={other}", Ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{path}?companyId={company}", Ct)).Status);
        }

        var account = Assert.Single((await _h.GetAsync(hr, $"/api/hrm/pay-groups/bank-accounts?companyId={company}", Ct)).Json.GetProperty("accounts").EnumerateArray());
        Assert.Equal("Salaries " + company, account.GetProperty("accountTitle").GetString());
        Assert.Equal(["accountTitle", "bankCode", "bankName", "currencyCode", "id"], account.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, "/api/hrm/pay/tax/rules", Ct)).Status);
    }

    [Fact]
    public async Task R_3270_FR_HRM_PRF_07_a_colleague_for_feedback_is_found_by_name_under_the_directory_rule_with_name_and_number_only()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var me = await org.HireAsync();
        var colleague = await org.HireAsync();
        var name = "Fara" + Guid.NewGuid().ToString("N")[..8];
        await _h.ExecAsync("update hrm.persons set first_name = $1 where id = (select person_id from hrm.employments where id = $2)", Ct, name, colleague.Employment);

        var found = await _h.GetAsync(me.User, $"/api/hrm/feedback/colleagues?search={name}", Ct);
        Assert.True(found.Status == HttpStatusCode.OK, found.Body);
        Assert.True(found.Json.GetProperty("people").GetArrayLength() == 1, found.Body);
        var person = Assert.Single(found.Json.GetProperty("people").EnumerateArray());
        Assert.Equal(colleague.Employment, person.GetProperty("employmentId").GetGuid());
        Assert.Equal(["employeeNo", "employmentId", "name"], person.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Empty((await _h.GetAsync(me.User, "/api/hrm/feedback/colleagues?search=" + name[..1], Ct)).Json.GetProperty("people").EnumerateArray());

        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.directory.staff_enabled", new { layer = "company", scopeId = org.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var closed = await _h.GetAsync(me.User, $"/api/hrm/feedback/colleagues?search={name}", Ct);
        Assert.False(closed.Json.GetProperty("enabled").GetBoolean());
        Assert.Empty(closed.Json.GetProperty("people").EnumerateArray());
    }

    [Fact]
    public async Task R_3255_FR_KRN_WFL_delegations_name_the_other_person_so_no_user_list_is_needed()
    {
        var from = await _h.UserAsync(Ct, null, "employee");
        var to = await _h.UserAsync(Ct, null, "employee");
        var today = CompanyToday;
        var made = await _h.PostAsync(from, "/api/iam/me/delegations", new { toUserId = to, from = today, to = today.AddDays(5), reason = "leave" }, Ct);
        Assert.True((int)made.Status is >= 200 and < 300, made.Body);
        var mine = await _h.GetAsync(from, "/api/iam/me/delegations", Ct);
        var name = await _h.ScalarAsync<string>("select display_name from iam.users where id = $1", Ct, to);
        Assert.Contains(name, mine.Body, StringComparison.Ordinal);
    }
}
