#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// Query performance of the task lists and the seven task reports (slice S1.67b, "task list and dashboards for 50,000 tasks under the target"; FR-HRM-TFA-55, -67; architecture
/// reference section 12, standard page p95 under 2 seconds): a customer of its own with many tasks (50,000 by default; <c>ERP_TASK_PERF_TASKS=10000</c> for the smaller run of
/// docs/performance/S1.67-tasks.md), written as copies of the rows the real services made (an approved task with its assignee, submission and history), spread over three
/// hundred employees and twenty units in every status; then every list and report page asked for as HR the way the screen asks, ten times each; the 95th percentile of each is
/// under two seconds.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
public sealed class TaskPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Samples = 10;
    private const int Employees = 300;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Tasks => int.TryParse(Environment.GetEnvironmentVariable("ERP_TASK_PERF_TASKS"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 50_000;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S167b_FR_HRM_TFA_55_the_task_lists_and_every_report_answer_at_p95_under_two_seconds_for_the_load_dataset()
    {
        var r = await TaskRig.CreateAsync(_h);
        var company = r.Org.Company;
        var places = new List<(Guid OrgUnit, Guid Branch)> { r.Org.Place };
        for (var i = 1; i < 20; i++)
        {
            places.Add(await _h.PlaceAsync(company, Ct));
        }

        // The template: one task made, worked and approved through the real services.
        var template = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        await r.StartedAsync(r.EmployeeUser, template);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, template, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(template);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var stopwatch = Stopwatch.StartNew();
        await CloneAsync(r, template, places, tag);
        var timings = new List<string> { $"tasks {Tasks}", $"employees {Employees}", $"load {stopwatch.Elapsed.TotalSeconds:0.0}s" };

        var from = ReportOrg.Iso(r.Org.Today.AddDays(-365));
        var to = ReportOrg.Iso(r.Org.Today);
        var someone = await _h.ScalarAsync<Guid>("select id from hrm.employments where employee_no = $1", Ct, "LE" + tag + "7");
        var pages = new (string Name, Guid User, string Url)[]
        {
            ("list, a page of 50 (HR)", r.Org.Hr, $"/api/hrm/tasks?companyId={company}&limit=50"),
            ("list, overdue (HR)", r.Org.Hr, $"/api/hrm/tasks?companyId={company}&overdue=true&limit=50"),
            ("list, one status (HR)", r.Org.Hr, $"/api/hrm/tasks?companyId={company}&status=in_progress&limit=50"),
            ("list, search by task number (HR)", r.Org.Hr, $"/api/hrm/tasks?companyId={company}&search=TSK-L{tag}-77&limit=50"),
            ("list, search by employee number (HR)", r.Org.Hr, $"/api/hrm/tasks?companyId={company}&search=LE{tag}7&limit=50"),
            ("own list (employee)", r.EmployeeUser, "/api/hrm/my/tasks?limit=50"),
            ("own list, due window (employee)", r.EmployeeUser, $"/api/hrm/my/tasks?dueFrom={ReportOrg.Iso(r.Org.Today)}&dueTo={ReportOrg.Iso(r.Org.Today.AddDays(30))}&limit=50"),
            ("assignment and completion, by department", r.Org.Hr, $"/api/hrm/task-reports/assignment-completion?companyId={company}&groupBy=department"),
            ("assignment and completion, by employee", r.Org.Hr, $"/api/hrm/task-reports/assignment-completion?companyId={company}&groupBy=employee&limit=100"),
            ("overdue", r.Org.Hr, $"/api/hrm/task-reports/overdue?companyId={company}&limit=100"),
            ("employee activity", r.Org.Hr, $"/api/hrm/task-reports/employee-activity?companyId={company}&employmentId={someone}&from={from}&to={to}&limit=100"),
            ("department performance", r.Org.Hr, $"/api/hrm/task-reports/department-performance?companyId={company}"),
            ("field activity by area", r.Org.Hr, $"/api/hrm/task-reports/field-activity-area?companyId={company}&groupBy=department"),
            ("completion turnaround", r.Org.Hr, $"/api/hrm/task-reports/completion-turnaround?companyId={company}"),
            ("review turnaround", r.Org.Hr, $"/api/hrm/task-reports/review-turnaround?companyId={company}"),
            ("a person's activity", r.Org.Hr, $"/api/hrm/employments/{someone}/task-activity?limit=100"),
            ("map (aggregated)", r.Org.Hr, $"/api/hrm/task-map?companyId={company}"),
        };

        foreach (var (name, user, url) in pages)
        {
            var warm = await _h.GetAsync(user, url, Ct); // the first call of a query shape compiles it
            Assert.True(warm.Status == HttpStatusCode.OK, name + ": " + warm.Body);
            var times = new List<long>();
            for (var i = 0; i < Samples; i++)
            {
                var watch = Stopwatch.StartNew();
                var answer = await _h.GetAsync(user, url, Ct);
                watch.Stop();
                Assert.Equal(HttpStatusCode.OK, answer.Status);
                times.Add(watch.ElapsedMilliseconds);
            }

            times.Sort();
            var p95 = times[(int)Math.Ceiling(Samples * 0.95) - 1];
            timings.Add($"{name}: median {times[Samples / 2]} ms, p95 {p95} ms");
            Assert.True(p95 < 2000, $"{name} took {p95} ms at p95 for {Tasks} tasks; {string.Join("; ", timings)}");
        }

        // The report equals its list at this size: every task of the company is one row of the by-department report's assigned counts.
        var assigned = (await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/assignment-completion?companyId={company}&groupBy=department&limit=500", Ct)).Json.GetProperty("items").EnumerateArray().Sum(i => i.GetProperty("assigned").GetInt64());
        var stored = await _h.ScalarAsync<long>("select count(*) from hrm.tasks t where t.company_id = $1 and t.status <> 'draft' and not t.is_group", Ct, company);
        Assert.Equal(stored, assigned);
        timings.Add($"assigned {assigned} = tasks {stored}");
        TestContext.Current.SendDiagnosticMessage("S1.67b load: " + string.Join("; ", timings));
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "s167b-load.txt"), string.Join("\n", timings), Ct);
    }

    /// <summary>Copies of real rows with new keys: 300 employees over twenty units and, spread over them, tasks in every status with their assignee, a submission and a history row.</summary>
    private async Task CloneAsync(TaskRig r, Guid template, List<(Guid OrgUnit, Guid Branch)> places, string tag)
    {
        var units = "array[" + string.Join(",", places.Select(p => $"'{p.OrgUnit}'")) + "]::uuid[]";
        var branches = "array[" + string.Join(",", places.Select(p => $"'{p.Branch}'")) + "]::uuid[]";
        var today = ReportOrg.Iso(r.Org.Today);
        var seed = r.Employee;
        var statements = new[]
        {
            $"""
            insert into hrm.persons
            select r.* from hrm.persons t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object('id', md5('{tag}p' || g)::uuid, 'person_no', 'LP{tag}' || g)) r
            where t.id = (select person_id from hrm.employments where id = '{seed}')
            """,
            $"""
            insert into hrm.employments
            select r.* from hrm.employments t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}e' || g)::uuid, 'person_id', md5('{tag}p' || g)::uuid,
                    'employee_no', 'LE{tag}' || g, 'user_ref', null, 'previous_employment_id', null)) r
            where t.id = '{seed}'
            """,
            $"""
            insert into hrm.employment_assignments
            select r.* from hrm.employment_assignments t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                    'org_unit_id', ({units})[1 + g % 20], 'branch_id', ({branches})[1 + g % 20], 'manager_employment_id', null)) r
            where t.id = (select id from hrm.employment_assignments where employment_id = '{seed}' and valid_to is null limit 1)
            """,
            $"""
            insert into hrm.tasks
            select r.* from hrm.tasks t, generate_series(1, {Tasks}) g,
                 lateral (select g % 10 as m, now() - make_interval(days => 1 + g % 120, hours => g % 24) as made) k,
                 lateral jsonb_populate_record(null::hrm.tasks, to_jsonb(t) || jsonb_build_object('id', md5('{tag}t' || g)::uuid, 'task_no', 'TSK-L{tag}-' || g,
                    'status', (array['assigned','acknowledged','in_progress','on_hold','submitted','returned','completed','completed','closed','rejected'])[1 + k.m],
                    'closure_reason', case when k.m = 8 then 'completed_archived' else null end,
                    'priority', (array['low','normal','high','urgent'])[1 + g % 4], 'org_unit_id', ({units})[1 + g % 20], 'workflow_instance_id', null,
                    'due_at', now() + make_interval(days => (g % 60) - 30), 'created_at', k.made, 'updated_at', k.made, 'rework_count', case when g % 7 = 0 then 1 else 0 end,
                    'acknowledged_at', k.made + interval '2 hours', 'started_at', k.made + interval '4 hours', 'submitted_at', case when k.m >= 4 then k.made + interval '1 day' else null end,
                    'completed_at', case when k.m in (6, 7, 8) then k.made + interval '2 days' else null end, 'closed_at', case when k.m = 8 then k.made + interval '3 days' else null end,
                    'reassign_flagged_at', null, 'row_version', 1)) r
            where t.id = '{template}'
            """,
            $"""
            insert into hrm.task_assignees
            select r.* from hrm.task_assignees t, generate_series(1, {Tasks}) g,
                 lateral jsonb_populate_record(null::hrm.task_assignees, to_jsonb(t) || jsonb_build_object('id', md5('{tag}n' || g)::uuid, 'task_id', md5('{tag}t' || g)::uuid,
                    'employment_id', case when g % {Employees} = 0 then '{seed}'::uuid else md5('{tag}e' || (1 + g % {Employees}))::uuid end,
                    'created_at', (select created_at from hrm.tasks where id = md5('{tag}t' || g)::uuid), 'row_version', 1)) r
            where t.task_id = '{template}'
            """,
            $"""
            insert into hrm.task_submissions
            select r.* from hrm.task_submissions t, generate_series(1, {Tasks}) g,
                 lateral (select g % 10 as m, (select created_at from hrm.tasks where id = md5('{tag}t' || g)::uuid) as made) k,
                 lateral jsonb_populate_record(null::hrm.task_submissions, to_jsonb(t) || jsonb_build_object('id', md5('{tag}s' || g)::uuid, 'task_id', md5('{tag}t' || g)::uuid,
                    'employment_id', case when g % {Employees} = 0 then '{seed}'::uuid else md5('{tag}e' || (1 + g % {Employees}))::uuid end, 'revision_no', 1,
                    'status', (array['submitted','returned','approved','approved','approved','rejected'])[k.m - 3], 'submitted_at', k.made + interval '1 day',
                    'decided_at', case when k.m = 4 then null else k.made + interval '1 day' + make_interval(hours => 1 + g % 72) end, 'row_version', 1)) r
            where g % 10 >= 4 and t.task_id = '{template}'
            """,
            $"""
            insert into hrm.task_activity
            select r.* from hrm.task_activity t, generate_series(1, {Tasks}) g,
                 lateral jsonb_populate_record(null::hrm.task_activity, to_jsonb(t) || jsonb_build_object('id', md5('{tag}y' || g)::uuid, 'task_id', md5('{tag}t' || g)::uuid,
                    'captured_at', (select created_at from hrm.tasks where id = md5('{tag}t' || g)::uuid) + interval '1 hour', 'received_at', (select created_at from hrm.tasks where id = md5('{tag}t' || g)::uuid) + interval '1 hour')) r
            where t.id = (select id from hrm.task_activity where task_id = '{template}' and kind = 'status' order by captured_at limit 1)
            """,
            "analyze hrm.persons, hrm.employments, hrm.employment_assignments, hrm.tasks, hrm.task_assignees, hrm.task_submissions, hrm.task_activity",
        };
        await using var connection = await _h.OwnerAsync(null, Ct);
        foreach (var sql in statements)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 900 };
            var watch = Stopwatch.StartNew();
            await command.ExecuteNonQueryAsync(Ct);
            TestContext.Current.SendDiagnosticMessage($"S1.67b load step {watch.Elapsed.TotalSeconds:0.0}s: {sql.Trim()[..50].ReplaceLineEndings(" ")}");
        }

        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.tasks where company_id = $1", Ct, r.Org.Company) >= Tasks);
    }
}
