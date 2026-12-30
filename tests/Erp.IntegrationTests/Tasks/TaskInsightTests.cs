#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.Hrm.Application.Tasks;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// The reads of field tasks part b (slice S1.67b items 12, 13, 14 and 16; FR-HRM-TFA-25, -33, -45, -49, -55 to -58, -67, -68; R-1052, R-1054, R-1055, R-1059): the employee's
/// filters and calendar range, the page "what my supervisor can see", one person's activity inside the scope, the seven reports under their permissions (an aggregate for the
/// scope, a person only for the reporting line), the "refresh assignees" action and the permission gates of every one.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskInsightTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "tins");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static List<string> TaskNos(Answer a) => [.. a.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("taskNo").GetString()!)];

    private static async Task<Guid> TaskAsync(TaskRig r, string type, Guid employment, object extra)
    {
        var draft = await r.DraftAsync(type, null, extra);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("id").GetGuid();
        var assigned = await r.AssignAsync(id, [employment]);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        return id;
    }

    [Trait("Requirement", "FR-HRM-TFA-25")]
    [Trait("Requirement", "FR-HRM-TFA-67")]
    [Fact]
    public async Task FR_HRM_TFA_25_the_employee_filters_by_priority_and_due_dates_and_the_manager_finds_a_task_by_the_assignees_employee_number()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var soon = await TaskAsync(r, type, r.Employee, new { title = "Soon and low", priority = "low", dueAt = _h.Clock.UtcNow.AddDays(1) });
        var later = await TaskAsync(r, type, r.Employee, new { title = "Later and urgent", priority = "urgent", dueAt = _h.Clock.UtcNow.AddDays(20) });
        var other = await TaskAsync(r, type, r.Colleague, new { title = "Colleague task", priority = "low", dueAt = _h.Clock.UtcNow.AddDays(2) });
        string No(Guid id) => _h.ScalarAsync<string>("select task_no from hrm.tasks where id = $1", Ct, id).GetAwaiter().GetResult();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);

        var mine = await _h.GetAsync(r.EmployeeUser, "/api/hrm/my/tasks", Ct);
        Assert.Equal([No(soon), No(later)], TaskNos(mine).Order(StringComparer.Ordinal));
        Assert.Equal([No(later)], TaskNos(await _h.GetAsync(r.EmployeeUser, "/api/hrm/my/tasks?priority=urgent", Ct)));
        var window = await _h.GetAsync(r.EmployeeUser, $"/api/hrm/my/tasks?dueFrom={Iso(today)}&dueTo={Iso(today.AddDays(5))}", Ct);
        Assert.Equal([No(soon)], TaskNos(window));
        Assert.Equal(today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), window.Json.GetProperty("items")[0].GetProperty("dueDate").GetString());

        var employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Colleague);
        var found = await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}?companyId={r.Org.Company}&search={employeeNo}", Ct);
        Assert.Equal([No(other)], TaskNos(found));
        var outside = await _h.GetAsync(r.OtherManagerUser, $"{TaskRig.Tasks}?companyId={r.Org.Company}&search={employeeNo}", Ct);
        Assert.Empty(TaskNos(outside)); // another unit's manager finds nothing of this team's work (R-992)
    }

    [Trait("Requirement", "FR-HRM-TFA-57")]
    [Fact]
    public async Task R2600_FR_HRM_TFA_57_FR_KRN_IAM_12_a_report_names_people_only_where_the_right_to_see_individuals_was_given()
    {
        var r = await TaskRig.CreateAsync(_h);
        await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        var user = await _h.UserAsync(Ct);
        await _h.GiveAsync(user, null, Ct, "hrm.tasks.reports.read", "hrm.tasks.read", "hrm.employments.read");
        await _h.GiveAsync(user, await _h.CompanyAsync(Ct), Ct, "hrm.tasks.analytics_individual", "hrm.tasks.read");
        var path = $"/api/hrm/task-reports/assignment-completion?companyId={r.Org.Company}";
        Assert.Equal(0, (await _h.GetAsync(user, path + "&groupBy=employee", Ct)).Json.GetProperty("total").GetInt32());
        Assert.NotEqual(0, (await _h.GetAsync(user, path, Ct)).Json.GetProperty("total").GetInt32()); // the figures of the department stay
        await _h.GiveAsync(user, r.Org.Company, Ct, "hrm.tasks.analytics_individual", "hrm.tasks.read");
        Assert.Equal(1, (await _h.GetAsync(user, path + "&groupBy=employee", Ct)).Json.GetProperty("total").GetInt32());
    }

    [Trait("Requirement", "FR-HRM-TFA-68")]
    [Fact]
    public async Task FR_HRM_TFA_68_the_employee_sees_who_sees_what_of_their_task_and_nobody_else_is_told_it_exists()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        var page = await _h.GetAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/visibility", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        Assert.Equal(TaskVisibilityRules.Items.Select(i => i.Code).Order(StringComparer.Ordinal), page.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()!).Order(StringComparer.Ordinal));
        var managerNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Manager);
        var header = page.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "header");
        Assert.Contains(header.GetProperty("parties").EnumerateArray(), p => p.GetProperty("kind").GetString() == "line_manager" && p.GetProperty("person").GetProperty("employeeNo").GetString() == managerNo);
        Assert.Equal("hrm.tasks.view_evidence", page.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "evidence").GetProperty("gate").GetString());
        Assert.True(page.Json.GetProperty("reviewerNotesHidden").GetBoolean());
        Assert.DoesNotContain("latitude", page.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/visibility", Ct)).Status); // the page is for an assignee
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{task}/visibility", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-49")]
    [Trait("Requirement", "FR-HRM-TFA-57")]
    [Fact]
    public async Task FR_HRM_TFA_57_a_person_reads_their_own_activity_the_reporting_line_reads_the_team_and_nobody_else_reads_anyone()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);

        var own = await _h.GetAsync(r.EmployeeUser, "/api/hrm/my/task-activity", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        Assert.Contains(own.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("toStatus").GetString() == "in_progress");
        Assert.DoesNotContain("comment", own.Body, StringComparison.OrdinalIgnoreCase); // statuses and times only
        Assert.Equal(1, own.Json.GetProperty("tasks").GetArrayLength());

        var line = await _h.GetAsync(r.ManagerUser, $"/api/hrm/employments/{r.Employee}/task-activity", Ct);
        Assert.True(line.Status == HttpStatusCode.OK, line.Body);
        Assert.Equal(own.Json.GetProperty("total").GetInt32(), line.Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"/api/hrm/employments/{r.Outsider}/task-activity", Ct)).Status); // outside the direct team
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.OtherManagerUser, $"/api/hrm/employments/{r.Employee}/task-activity", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ColleagueUser, $"/api/hrm/employments/{r.Employee}/task-activity", Ct)).Status); // a colleague has no analytics permission
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Hr, $"/api/hrm/employments/{r.Employee}/task-activity", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-52")]
    [Fact]
    public async Task FR_HRM_TFA_52_every_gated_view_is_refused_to_the_employee_who_holds_none_of_the_permissions()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        foreach (var path in new[]
        {
            "/api/hrm/task-reports/overdue", "/api/hrm/task-reports/assignment-completion", "/api/hrm/task-map", "/api/hrm/task-map?detail=true",
            $"/api/hrm/employments/{r.Colleague}/task-activity",
        })
        {
            var refused = await _h.GetAsync(r.EmployeeUser, path, Ct);
            Assert.True(refused.Status == HttpStatusCode.Forbidden, path + ": " + refused.Body);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/refresh-assignees", new { }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-55")]
    [Trait("Requirement", "FR-HRM-TFA-57")]
    [Fact]
    public async Task FR_HRM_TFA_55_the_reports_count_what_the_scope_holds_and_a_person_is_named_only_to_the_reporting_line()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var approved = await TaskAsync(r, type, r.Employee, new { title = "Approved", dueAt = _h.Clock.UtcNow.AddDays(3) });
        await r.StartedAsync(r.EmployeeUser, approved);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, approved, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(approved);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
        var late = await TaskAsync(r, type, r.Colleague, new { title = "Late", dueAt = _h.Clock.UtcNow.AddDays(1) });
        await TaskAsync(r, type, r.Colleague, new { title = "Open", dueAt = _h.Clock.UtcNow.AddDays(9) });
        await _h.ExecAsync("update hrm.tasks set due_at = now() - interval '3 days' where id = $1", Ct, late);
        var all = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/assignment-completion?companyId={r.Org.Company}&groupBy=employee", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        var rows = all.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.True(rows.Count >= 2, all.Body);
        var employeeNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Employee);
        var colleagueNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Colleague);
        var e = rows.Single(x => x.GetProperty("group").GetString() == employeeNo);
        var c = rows.Single(x => x.GetProperty("group").GetString() == colleagueNo);
        Assert.Equal((1, 1, 0, 0), (e.GetProperty("assigned").GetInt32(), e.GetProperty("completed").GetInt32(), e.GetProperty("pending").GetInt32(), e.GetProperty("overdue").GetInt32()));
        Assert.Equal((2, 0, 2, 1), (c.GetProperty("assigned").GetInt32(), c.GetProperty("completed").GetInt32(), c.GetProperty("pending").GetInt32(), c.GetProperty("overdue").GetInt32()));
        Assert.NotEmpty(all.Json.GetProperty("definitions").EnumerateArray());

        // The overdue list names the owner and the age; the reporting line sees the team's, another unit's manager sees none of it.
        var overdue = await _h.GetAsync(r.ManagerUser, $"/api/hrm/task-reports/overdue?companyId={r.Org.Company}", Ct);
        Assert.Equal(1, overdue.Json.GetProperty("total").GetInt32());
        Assert.Equal(colleagueNo, overdue.Json.GetProperty("items")[0].GetProperty("employeeNo").GetString());
        Assert.True(overdue.Json.GetProperty("items")[0].GetProperty("ageDays").GetInt32() >= 2);
        Assert.Equal(0, (await _h.GetAsync(r.OtherManagerUser, $"/api/hrm/task-reports/overdue?companyId={r.Org.Company}", Ct)).Json.GetProperty("total").GetInt32());

        // G33 (B170): the activity of one person needs the person; the line manager reads it for the team, another unit's manager reads nothing.
        var activity = $"/api/hrm/task-reports/employee-activity?companyId={r.Org.Company}";
        var nobody = await _h.GetAsync(r.ManagerUser, activity, Ct);
        Assert.True(nobody.Status == HttpStatusCode.BadRequest && nobody.Body.Contains("employmentId", StringComparison.Ordinal), nobody.Body);
        var steps = await _h.GetAsync(r.ManagerUser, $"{activity}&employmentId={r.Employee}&limit=100&offset=0", Ct);
        Assert.True(steps.Json.GetProperty("total").GetInt32() > 0, steps.Body);
        WebAnswers.Same("task-employee-activity", steps.Json, "code", "group", "columns", "kind");
        Assert.Equal(0, (await _h.GetAsync(r.OtherManagerUser, $"{activity}&employmentId={r.Employee}", Ct)).Json.GetProperty("total").GetInt32());

        // Measures: completion against due, rework and turnaround for the unit, from recorded times only.
        var performance = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/department-performance?companyId={r.Org.Company}", Ct);
        Assert.True(performance.Status == HttpStatusCode.OK, performance.Body);
        var unit = performance.Json.GetProperty("items")[0];
        Assert.Equal(3, unit.GetProperty("assigned").GetInt32());
        Assert.Equal(1, unit.GetProperty("completed").GetInt32());
        Assert.Equal(1m, unit.GetProperty("onTimeRate").GetDecimal());
        Assert.Equal(0m, unit.GetProperty("reworkRate").GetDecimal());
        Assert.True(unit.GetProperty("avgTurnaroundMinutes").GetDecimal() >= 0m);
        var review2 = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/review-turnaround?companyId={r.Org.Company}", Ct);
        Assert.Equal(1, review2.Json.GetProperty("items")[0].GetProperty("submissions").GetInt32());
        Assert.Equal(1, (await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/completion-turnaround?companyId={r.Org.Company}", Ct)).Json.GetProperty("items")[0].GetProperty("completed").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Org.Hr, "/api/hrm/task-reports/nothing", Ct)).Status);
        var bad = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/field-activity-area?companyId={r.Org.Company}&groupBy=employee", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status); // location results are never grouped by employee (TFA-56)

        // Senior management: aggregates for the scope with the reports permission only; a report that names people also needs the analytics permission (TFA-57).
        var role = await _h.RoleAsync(Ct, ["hrm.tasks.reports.read"], [("hrm.tasks.reports", "all")]);
        var senior = await _h.UserAsync(Ct);
        await _h.AssignAsync(senior, role, null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(senior, $"/api/hrm/task-reports/department-performance?companyId={r.Org.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(senior, $"/api/hrm/task-reports/assignment-completion?companyId={r.Org.Company}", Ct)).Status); // default grouping is not by person
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(senior, $"/api/hrm/task-reports/assignment-completion?companyId={r.Org.Company}&groupBy=employee", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(senior, $"/api/hrm/task-reports/overdue?companyId={r.Org.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(senior, $"/api/hrm/task-reports/employee-activity?companyId={r.Org.Company}&employmentId={r.Employee}", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-11")]
    [Fact]
    public async Task FR_HRM_TFA_11_refresh_assignees_adds_only_the_people_who_joined_the_team_and_the_same_checks_apply()
    {
        var r = await TaskRig.CreateAsync(_h);

        // Shared: one task, several assignees; a newcomer to the manager's team joins the same task.
        var shared = await r.DraftAsync(await r.TypeAsync(mode: "shared"));
        var sharedId = shared.Json.GetProperty("id").GetGuid();
        var team = new { assignees = new[] { new { kind = "team", id = r.Manager } } };
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/assign", team, Ct)).Status);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.task_assignees where task_id = $1 and active", Ct, sharedId));
        var nothing = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/refresh-assignees", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, nothing.Status);
        Assert.Contains("errors.hrm.task.refresh_nothing_to_add", nothing.Body, StringComparison.Ordinal);

        var (joiner, _) = await r.Org.HireAsync("employee", r.Manager);
        var refreshed = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/refresh-assignees", new { }, Ct);
        Assert.True(refreshed.Status == HttpStatusCode.OK, refreshed.Body);
        Assert.Equal([joiner], refreshed.Json.GetProperty("added").EnumerateArray().Select(a => a.GetProperty("employmentId").GetGuid()));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.task_assignees where task_id = $1 and active", Ct, sharedId));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/refresh-assignees", new { }, Ct)).Status); // nobody twice

        // A person taken off the task by a reassignment is not put back by a refresh.
        var moved = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/reassign", new { fromEmploymentId = r.Colleague, toEmploymentId = r.Outsider, reason = "Cover" }, Ct);
        Assert.True(moved.Status is HttpStatusCode.OK or HttpStatusCode.Forbidden, moved.Body); // the outsider is outside the manager's scope: refused, the colleague stays
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{sharedId}/refresh-assignees", new { }, Ct)).Status);

        // Each: the newcomer gets an instance of their own with the checkpoints copied; a task given to named people has nothing to refresh.
        var eachType = await r.TypeAsync(mode: "each", checkpoints: [new { title = "Photograph the meter", required = true }]);
        var each = await r.DraftAsync(eachType);
        var eachId = each.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{eachId}/assign", team, Ct)).Status);
        var before = await _h.ScalarAsync<long>("select count(*) from hrm.tasks where parent_task_id = $1", Ct, eachId);
        var (second, _) = await r.Org.HireAsync("employee", r.Manager);
        var more = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{eachId}/refresh-assignees", new { }, Ct);
        Assert.True(more.Status == HttpStatusCode.OK, more.Body);
        Assert.Equal(before + 1, await _h.ScalarAsync<long>("select count(*) from hrm.tasks where parent_task_id = $1", Ct, eachId));
        var instance = more.Json.GetProperty("instances")[0].GetProperty("id").GetGuid();
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.task_checkpoints where task_id = $1", Ct, instance));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.task_assignees where task_id = $1 and employment_id = $2 and active", Ct, instance, second));
        var named = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        var none = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{named}/refresh-assignees", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, none.Status);
        Assert.Contains("errors.hrm.task.refresh_no_groups", none.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.OtherManagerUser, $"{TaskRig.Tasks}/{sharedId}/refresh-assignees", new { }, Ct)).Status);
    }
}
