#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Setup;

/// <summary>
/// Gap part G16 (FR-ADM-ONB-03, FR-KRN-MET-01, -02): the readiness list of human resources and payroll checked against real records, and a compulsory own field demanded only where it
/// can be typed, with the employment's own fields filled afterwards. Through the real API, the real access engine and a real PostgreSQL, in a customer of its own.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SetupPlanningTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Readiness = "/api/cfg/readiness";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "gsu");
        _h.Clock.Reset();
        // The tests share the customer: a field one of them made compulsory is not left in the way of the next.
        await _h.ExecAsync("update cfg.custom_field_defs set is_required = false", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static void Expect(HttpStatusCode expected, Answer answer) =>
        Assert.True(answer.Status == expected, $"expected {expected}, got {answer.Status}: {answer.Body}");

    private static JsonElement.ArrayEnumerator HrItems(JsonElement overview) =>
        overview.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("moduleId").GetString() == "hrm").GetProperty("items").EnumerateArray();

    private async Task<Dictionary<string, JsonElement>> ItemsAsync(Guid user, Guid company)
    {
        var answer = await _h.GetAsync(user, $"{Readiness}?companyId={company}", Ct);
        Expect(HttpStatusCode.OK, answer);
        return HrItems(answer.Json).ToDictionary(i => i.GetProperty("taskKey").GetString()!, i => i.Clone(), StringComparer.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-ONB-03")]
    public async Task FR_ADM_ONB_03_the_hr_list_names_what_is_missing_with_its_page_and_each_item_follows_the_records()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.CompanyAsync(Ct);

        var before = await ItemsAsync(admin, company);
        Assert.Equal(
            ["approvers", "attendance_policy", "leave", "notice_policy", "pay_calendar", "pay_group", "payroll_second_person", "probation_policy", "salary_structure", "shift"],
            before.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["approvers", "leave", "pay_calendar", "pay_group", "payroll_second_person", "salary_structure"], before.Where(i => i.Value.GetProperty("required").GetBoolean()).Select(i => i.Key).Order(StringComparer.Ordinal));
        Assert.All(before.Values, i =>
        {
            Assert.False(i.GetProperty("manual").GetBoolean()); // every item is decided by a check, never ticked
            Assert.StartsWith("/", i.GetProperty("link").GetString(), StringComparison.Ordinal);
        });
        foreach (var key in new[] { "pay_group", "salary_structure", "shift", "attendance_policy", "probation_policy", "notice_policy", "leave" })
        {
            Assert.Equal("pending", before[key].GetProperty("status").GetString());
        }

        Assert.Equal("setup.messages.leave_type_missing", before["leave"].GetProperty("messageKey").GetString());
        // What the checklist page is tested with (R-3441).
        var opened = await _h.GetAsync(admin, $"{Readiness}?companyId={company}", Ct);
        WebAnswers.Same("readiness-hr", opened.Json.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("moduleId").GetString() == "hrm"), "taskKey", "status", "messageKey", "link", "moduleId", "titleKey", "kind", "level");
        var refused = await _h.PostAsync(admin, Readiness + "/hrm/go-live", new { companyId = company }, Ct);
        Expect(HttpStatusCode.BadRequest, refused);

        // The records, one by one.
        var group = (Guid)(await _h.RowAsync("hrm.pay_groups", company, new Dictionary<string, object?> { ["is_active"] = true }, Ct))["id"]!;
        await _h.RowAsync("hrm.pay_periods", company, new Dictionary<string, object?> { ["pay_group_id"] = group, ["start_date"] = Today.AddDays(-10), ["end_date"] = Today.AddDays(20), ["cut_off_date"] = Today.AddDays(18), ["payment_date"] = Today.AddDays(22) }, Ct);
        await _h.RowAsync("hrm.salary_structures", company, new Dictionary<string, object?> { ["is_active"] = true }, Ct);
        await _h.RowAsync("hrm.shifts", company, new Dictionary<string, object?> { ["is_active"] = true }, Ct);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var type = await _h.PostAsync(hr, "/api/hrm/leave-types", new
        {
            companyId = company, code = "ANNUAL", nameI18n = new { en = "Annual", ur = "سالانہ" }, isPaid = true, counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Expect(HttpStatusCode.Created, type);
        Assert.Equal("setup.messages.leave_policy_missing", (await ItemsAsync(admin, company))["leave"].GetProperty("messageKey").GetString());
        var from = Today.AddDays(-30);
        var (leave, _) = await _h.ActivePolicyAsync(hr, company, "leave", new { types = new[] { new { leaveType = "ANNUAL", entitlement = new { model = "manual" } } } }, from, Ct);
        Expect(HttpStatusCode.OK, await _h.ActivateSetAsync(hr, company, "leave", from, Ct, (leave, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }])));
        var (probation, _) = await _h.ActivePolicyAsync(hr, company, "probation", new { months = 3 }, from, Ct);
        Expect(HttpStatusCode.OK, await _h.ActivateSetAsync(hr, company, "probation", from, Ct, (probation, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }])));

        // Approvers: the HR administrator above holds the role the HR routes name; payroll needs two different people.
        await _h.UserAsync(Ct, null, "line_manager");
        await _h.UserAsync(Ct, null, "finance_approver");
        await _h.UserAsync(Ct, null, "payroll_approver");
        var one = await ItemsAsync(admin, company);
        Assert.Equal("pending", one["payroll_second_person"].GetProperty("status").GetString());
        await _h.UserAsync(Ct, null, "payroll_officer");
        await _h.UserAsync(Ct, null, "payroll_manager");

        var after = await ItemsAsync(admin, company);
        foreach (var key in new[] { "pay_group", "pay_calendar", "salary_structure", "shift", "leave", "probation_policy", "payroll_second_person", "approvers" })
        {
            Assert.True(after[key].GetProperty("status").GetString() == "done", key + ": " + after[key]);
        }

        Assert.Equal("pending", after["attendance_policy"].GetProperty("status").GetString());
        var live = await _h.PostAsync(admin, Readiness + "/hrm/go-live", new { companyId = company }, Ct);
        Expect(HttpStatusCode.OK, live); // only optional items are open: no reason is asked
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-ONB-03")]
    public async Task FR_ADM_ONB_03_a_company_that_is_live_stays_live_whatever_the_list_says_now()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.CompanyAsync(Ct);
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, Readiness + "/hrm/go-live", new { companyId = company, overrideReason = "Paid from the old system until March" }, Ct));
        var overview = await _h.GetAsync(admin, $"{Readiness}?companyId={company}", Ct);
        var module = overview.Json.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("moduleId").GetString() == "hrm");
        Assert.True(module.GetProperty("isLive").GetBoolean());
        Assert.True(module.GetProperty("requiredDone").GetInt32() < module.GetProperty("requiredTotal").GetInt32());
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-MET-02")]
    public async Task FR_KRN_MET_02_a_compulsory_field_is_demanded_where_it_is_sent_and_filled_later_for_an_employment_without_it()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(hr, "/api/hrm/employments", EmploymentTestSupport.HireBody(company, place, person: person), Ct);
        Expect(HttpStatusCode.Created, hired);
        var employment = hired.Json.GetProperty("id").GetGuid();
        const string key = "badge";
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/cfg/custom-fields", new { entityType = "hrm.employments", fieldKey = key, dataType = "text", label = new { en = "Badge" }, isRequired = true }, Ct));
        var version = () => _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment);
        var definitions = await _h.GetAsync(hr, $"/api/kernel/custom-fields/hrm.employments?companyId={company}", Ct);
        Expect(HttpStatusCode.OK, definitions);
        WebAnswers.Same("own-fields-employment", definitions.Json, "fieldKey", "dataType", "access");

        var empty = await _h.PutAsync(hr, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?>(), rowVersion = await version() }, Ct);
        Expect(HttpStatusCode.BadRequest, empty);
        Assert.Contains("errors.custom.required", empty.Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.BadRequest, await _h.PutAsync(hr, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?> { [key] = "B-1" } }, Ct));
        var filled = await _h.PutAsync(hr, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?> { [key] = "B-1" }, rowVersion = await version() }, Ct);
        Expect(HttpStatusCode.OK, filled);
        Assert.Equal("B-1", await _h.ScalarAsync<string>("select custom ->> $2 from hrm.employments where id = $1", Ct, employment, key));
        Expect(HttpStatusCode.Conflict, await _h.PutAsync(hr, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?> { [key] = "B-2" }, rowVersion = 1 }, Ct));

        // Nobody changes their own, and a person who may only read may not.
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, employment, hr);
        Expect(HttpStatusCode.Forbidden, await _h.PutAsync(hr, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?> { [key] = "MINE" }, rowVersion = await version() }, Ct));
        var reader = await _h.UserAsync(Ct, null, "line_manager");
        Expect(HttpStatusCode.Forbidden, await _h.PutAsync(reader, $"/api/hrm/employments/{employment}/custom", new { custom = new Dictionary<string, object?> { [key] = "X" }, rowVersion = await version() }, Ct));

        // A position made before the field was compulsory is still changed when the change sends no own fields, and is asked when it does.
        var unit = place.OrgUnit;
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, unit);
        var made = await _h.PostAsync(hr, "/api/hrm/positions", new { companyId = company, positionCode = "G16-" + Guid.NewGuid().ToString("N")[..6], title = "Clerk", orgUnitId = unit, budgetedFte = 1m, validFrom = Iso(Today.AddDays(-30)) }, Ct);
        Expect(HttpStatusCode.Created, made);
        var position = made.Json.GetProperty("id").GetGuid();
        var post = "post_" + Guid.NewGuid().ToString("N")[..8];
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/cfg/custom-fields", new { entityType = "hrm.positions", fieldKey = post, dataType = "text", label = new { en = "Post code" }, isRequired = true }, Ct));
        var positionVersion = () => _h.ScalarAsync<long>("select row_version from hrm.positions where id = $1", Ct, position);
        var untouched = await _h.PostAsync(hr, $"/api/hrm/positions/{position}/changes", new { effectiveDate = Iso(Today), budgetedFte = 2m, rowVersion = await positionVersion() }, Ct);
        Assert.True(untouched.Status is HttpStatusCode.OK or HttpStatusCode.Created, untouched.Body);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-POS-05")]
    [Trait("Requirement", "FR-HRM-RPT-03")]
    public async Task FR_HRM_POS_05_the_answers_the_reorganisation_and_report_pages_are_built_on_and_a_split_with_a_compulsory_position_field()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, place.OrgUnit);
        async Task<Guid> PositionAsync(string code, decimal budget)
        {
            var made = await _h.PostAsync(hr, "/api/hrm/positions", new { companyId = company, positionCode = code, title = "Title " + code, orgUnitId = place.OrgUnit, budgetedFte = budget, validFrom = Iso(Today.AddDays(-365)) }, Ct);
            Expect(HttpStatusCode.Created, made);
            return made.Json.GetProperty("id").GetGuid();
        }

        await PositionAsync("CLERK", 2m);
        await PositionAsync("TYPIST", 1m);
        await PositionAsync("DRIVER", 2m);
        var created = await _h.PostAsync(hr, "/api/hrm/restructures", new { companyId = company, name = "Office reorganisation", effectiveDate = Iso(Today.AddDays(10)), reasonCode = "business_need" }, Ct);
        Expect(HttpStatusCode.Created, created);
        var id = created.Json.GetProperty("id").GetGuid();
        var steps = new object[]
        {
            new { kind = "merge", plan = (object)new { from = "TYPIST", into = "CLERK", addBudget = true } },
            new { kind = "split", plan = (object)new { from = "DRIVER", remainingFte = 1, parts = new[] { new { code = "ARCHIVIST", title = "Archivist", budgetedFte = 1, holders = Array.Empty<Guid>() } } } },
        };
        // A second change of one position on the same day is said by the preview, not first found at publication.
        Expect(HttpStatusCode.OK, await _h.PutAsync(hr, $"/api/hrm/restructures/{id}/steps", new { steps = new[] { steps[0], new { kind = "move", plan = (object)new { position = "CLERK", clearReportsTo = true } } } }, Ct));
        var twice = await _h.GetAsync(hr, $"/api/hrm/restructures/{id}/impact", Ct);
        Assert.False(twice.Json.GetProperty("impact").GetProperty("canPublish").GetBoolean());
        Assert.Equal("errors.hrm.restructure.position_changed_twice", twice.Json.GetProperty("impact").GetProperty("problems")[0].GetProperty("error").GetString());

        // A position field made compulsory afterwards: the positions a step makes have nobody to type it (R-3848).
        Expect(HttpStatusCode.OK, await _h.PutAsync(hr, $"/api/hrm/restructures/{id}/steps", new { steps }, Ct));
        var impact = await _h.GetAsync(hr, $"/api/hrm/restructures/{id}/impact", Ct);
        Expect(HttpStatusCode.OK, impact);
        WebAnswers.Same("restructure-impact", impact.Json);
        var listed = await _h.GetAsync(hr, $"/api/hrm/restructure-steps?restructureId={id}&limit=50", Ct);
        Expect(HttpStatusCode.OK, listed);
        // The generated list answers in no fixed order; the page sorts by step number, so the recorded answer is compared that way.
        var inOrder = System.Text.Json.Nodes.JsonNode.Parse(listed.Body)!.AsObject();
        inOrder["items"] = new System.Text.Json.Nodes.JsonArray([.. inOrder["items"]!.AsArray().OrderBy(i => i!["stepNo"]!.GetValue<int>()).Select(i => i!.DeepClone())]);
        WebAnswers.Same("restructure-steps", JsonSerializer.SerializeToElement(inOrder), "kind", "from", "into", "code");

        var cloned = await _h.PostAsync(hr, "/api/hrm/report-catalogue/hr.employee_master/clone", new { name = "Names and titles", columns = new[] { "employeeNo", "title" }, filters = new Dictionary<string, string> { ["status"] = "active" }, sort = new { column = "title", direction = "desc" } }, Ct);
        Expect(HttpStatusCode.Created, cloned);
        var views = await _h.GetAsync(hr, "/api/cfg/saved-views?list=hrm.report.employee_master", Ct);
        Expect(HttpStatusCode.OK, views);
        WebAnswers.Same("report-views", views.Json, "name", "status", "field", "direction", "clonedFrom");
        var view = views.Json[0];
        // Changing the view is the owner's: the kernel's own saved-view address takes what the page sends.
        var changed = await _h.PutAsync(hr, $"/api/cfg/saved-views/{view.GetProperty("id").GetGuid()}", new
        {
            listKey = "hrm.report.employee_master", name = "Names only", rowVersion = view.GetProperty("rowVersion").GetInt64(),
            definition = new { filters = new Dictionary<string, string>(), sort = (object?)null, columns = new[] { new { field = "employeeNo" } }, clonedFrom = "hr.employee_master" },
        }, Ct);
        Expect(HttpStatusCode.OK, changed);
        Expect(HttpStatusCode.NotFound, await _h.PutAsync(admin, $"/api/cfg/saved-views/{view.GetProperty("id").GetGuid()}", new { listKey = "hrm.report.employee_master", name = "Mine now", rowVersion = 2, definition = new { } }, Ct));

        var requisition = await _h.RowAsync("hrm.requisitions", company, new Dictionary<string, object?> { ["job_title"] = "Archivist", ["status"] = "draft" }, Ct);
        Assert.NotNull(requisition["id"]);
        var requests = await _h.GetAsync(hr, $"/api/hrm/recruitment/requisitions?companyId={company}&page=1&pageSize=100", Ct);
        Expect(HttpStatusCode.OK, requests);
        WebAnswers.Same("requisition-list", requests.Json, "status", "jobTitle");

        // Publishing makes the new position although a compulsory field on positions exists by then.
        var post = "post_" + Guid.NewGuid().ToString("N")[..8];
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/cfg/custom-fields", new { entityType = "hrm.positions", fieldKey = post, dataType = "text", label = new { en = "Post code" }, isRequired = true }, Ct));
        var approver = await _h.UserAsync(Ct, null, "hr_admin"); // before the request: with one other HR administrator in the shared customer the task would be that person's alone
        Expect(HttpStatusCode.Accepted, await _h.PostAsync(hr, $"/api/hrm/restructures/{id}/submit", new { }, Ct));
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.restructures where id = $1", Ct, id);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Expect(HttpStatusCode.OK, approved);
        var published = await _h.PostAsync(hr, $"/api/hrm/restructures/{id}/publish", new { }, Ct);
        Expect(HttpStatusCode.OK, published);
    }
}
