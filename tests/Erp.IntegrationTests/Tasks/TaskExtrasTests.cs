#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// G11 (Release 1, group B): the start date, business activity, place, company fields and waited-for tasks of a task (FR-HRM-TFA-03, -06, -65), completion by month and
/// the reviewer's name in the reports (FR-HRM-TFA-55), and tasks that repeat (FR-HRM-TFA-08), through the real API, access engine, worker and PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskExtrasTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Repeats = "/api/hrm/task-recurrences";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "tsx");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private async Task<Guid> AdminAsync() => await _h.UserAsync(Ct, null, "tenant_admin");

    [Trait("Requirement", "FR-HRM-TFA-03")]
    [Trait("Requirement", "FR-HRM-TFA-06")]
    [Trait("Requirement", "FR-HRM-TFA-65")]
    [Fact]
    public async Task FR_HRM_TFA_03_a_task_keeps_and_shows_its_start_activity_place_company_field_and_what_it_waits_for()
    {
        var r = await TaskRig.CreateAsync(_h);
        var admin = await AdminAsync();
        var list = await _h.ScalarAsync<Guid>("select id from cfg.option_lists where code = 'hrm.task_activities'", Ct);
        var item = await _h.PostAsync(admin, $"/api/cfg/option-lists/{list}/items", new { code = "audit", label = new { en = "Audit work", ur = "آڈٹ کا کام" } }, Ct);
        Assert.True(item.Status is HttpStatusCode.Created or HttpStatusCode.OK, item.Body);
        var field = await _h.PostAsync(admin, "/api/cfg/custom-fields", new { entityType = "hrm.tasks", fieldKey = "gate_no", dataType = "text", label = new { en = "Gate number", ur = "گیٹ نمبر" } }, Ct);
        Assert.True(field.Status == HttpStatusCode.Created, field.Body);

        var type = await r.TypeAsync();
        var first = (await r.DraftAsync(type)).Json;
        var other = (await r.DraftAsync(type, user: r.OtherManagerUser)).Json;
        var made = await r.DraftAsync(type, extra: new
        {
            startDate = Iso(r.Org.Today), activityCode = "audit", custom = new { gate_no = "7" }, orgUnitId = r.Org.Place.OrgUnit,
            dependsOn = new[] { first.GetProperty("id").GetGuid(), other.GetProperty("id").GetGuid() }, blockStart = true,
        });
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var body = (await r.GetAsync(r.ManagerUser, made.Json.GetProperty("id").GetGuid())).Json;
        Assert.Equal(Iso(r.Org.Today), body.GetProperty("startDate").GetString());
        Assert.Equal("Audit work", body.GetProperty("activity").GetProperty("name").GetProperty("en").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("orgUnit").GetProperty("code").GetString()));
        Assert.Equal("7", body.GetProperty("custom").GetProperty("gate_no").GetString());
        var waits = body.GetProperty("dependencies").EnumerateArray().ToList();
        Assert.Equal(2, waits.Count);
        var mine = waits.Single(w => w.GetProperty("id").GetGuid() == first.GetProperty("id").GetGuid());
        Assert.Equal("Inspect the meter", mine.GetProperty("title").GetString());
        var theirs = waits.Single(w => w.GetProperty("id").GetGuid() == other.GetProperty("id").GetGuid());
        Assert.False(theirs.GetProperty("readable").GetBoolean()); // another manager's draft: the number only (R-3291)
        Assert.Equal(JsonValueKind.Null, theirs.GetProperty("title").ValueKind);

        var unknown = await r.DraftAsync(type, extra: new { activityCode = "nothing" });
        Assert.Contains("errors.hrm.task.activity_invalid", unknown.Body, StringComparison.Ordinal);
        Assert.Contains("audit", (await _h.GetAsync(r.ManagerUser, "/api/hrm/task-activities", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-TFA-03")]
    [Fact]
    public async Task FR_HRM_TFA_08_a_changed_draft_keeps_the_evidence_rules_of_its_template()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        await TemplateAsync(r, type, "evidence", new { photos = 2 });
        var draft = await r.DraftAsync(type, extra: new { templateCode = "evidence" });
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var changed = await _h.PutAsync(r.ManagerUser, $"{TaskRig.Tasks}/{draft.Json.GetProperty("id").GetGuid()}",
            new { typeCode = type, title = "Changed", priority = "high", dueAt = _h.Clock.UtcNow.AddDays(3), rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal(2, changed.Json.GetProperty("evidenceRules").GetProperty("photos").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, changed.Json.GetProperty("templateId").ValueKind);
    }

    [Trait("Requirement", "FR-HRM-TFA-55")]
    [Trait("Requirement", "FR-HRM-TFA-57")]
    [Fact]
    public async Task FR_HRM_TFA_55_completion_is_counted_by_month_and_reviewers_are_named_only_to_who_may_see_individuals()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var task = await r.AssignedAsync(type, r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done", fileIds = Array.Empty<Guid>() })).Status);
        var (review, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);

        var month = r.Org.Today.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var code in new[] { "assignment-completion", "completion-turnaround" })
        {
            var report = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/{code}?companyId={r.Org.Company}&groupBy=month", Ct);
            Assert.True(report.Status == HttpStatusCode.OK, report.Body);
            var row = report.Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("group").GetString() == month);
            Assert.True(row.GetProperty("completed").GetInt32() >= 1, report.Body);
        }

        var name = await _h.ScalarAsync<string>("select display_name from iam.users where id = $1", Ct, r.ManagerUser);
        var reviewers = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-reports/review-turnaround?companyId={r.Org.Company}", Ct);
        Assert.True(reviewers.Status == HttpStatusCode.OK, reviewers.Body);
        Assert.Equal("reviewer", reviewers.Json.GetProperty("group").GetString());
        Assert.Contains(reviewers.Json.GetProperty("items").EnumerateArray(), x => x.GetProperty("group").GetString() == name);
        Assert.DoesNotContain("groupId", reviewers.Json.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));

        var role = await _h.RoleAsync(Ct, ["hrm.tasks.reports.read"], [("hrm.tasks.reports", "all")], null);
        var counter = await _h.UserAsync(Ct);
        await _h.AssignAsync(counter, role, null, _h.Today.AddDays(-1), null, Ct);
        var byType = await _h.GetAsync(counter, $"/api/hrm/task-reports/review-turnaround?companyId={r.Org.Company}", Ct);
        Assert.Equal("type", byType.Json.GetProperty("group").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(counter, $"/api/hrm/task-reports/review-turnaround?companyId={r.Org.Company}&groupBy=reviewer", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-08")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_TFA_08_a_repeating_task_is_made_and_assigned_once_a_day_with_the_rights_of_who_set_it_up()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        await TemplateAsync(r, type, "patrol", null);

        var raised = await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.assigned'");

        // A rule that reaches somebody outside the manager's scope is refused at once, and trying it leaves nothing behind.
        var outside = await _h.PostAsync(r.ManagerUser, Repeats, Rule(r, r.Outsider), Ct);
        Assert.Contains("errors.hrm.task.assignee_out_of_scope", outside.Body, StringComparison.Ordinal);
        var saved = await _h.PostAsync(r.ManagerUser, Repeats, Rule(r, r.Employee), Ct);
        Assert.True(saved.Status == HttpStatusCode.Created, saved.Body);
        var rule = saved.Json.GetProperty("id").GetGuid();
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.tasks where title = 'Night patrol'"));
        Assert.Equal(raised, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.assigned'"));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.OtherManagerUser, $"{Repeats}/{rule}/stop", new { }, Ct)).Status);
        Assert.DoesNotContain(rule.ToString(), (await _h.GetAsync(r.OtherManagerUser, $"{Repeats}?companyId={r.Org.Company}", Ct)).Body, StringComparison.Ordinal);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        async Task RunAsync()
        {
            await rig.QueueAsync("hrm.task_recurrence", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        await RunAsync();
        await RunAsync();
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.tasks where title = 'Night patrol' and status = 'assigned' and created_by = $1 and start_date = due_at::date - 1", r.ManagerUser));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_recurrence_runs where recurrence_id = $1 and task_id is not null", rule));
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.tasks where title = 'Night patrol'"));

        // A day that cannot be made is recorded with the reason and the owner is told; nothing half-made is left.
        await _h.ExecAsync("update hrm.task_templates set status = 'retired' where code = 'patrol'", Ct);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.tasks where title = 'Night patrol'"));
        Assert.Equal("errors.hrm.task.template_unknown", await _h.ScalarAsync<string>("select last_error from hrm.task_recurrences where id = $1", Ct, rule));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.notice.repeat_failed' and aggregate_id = $1", rule));

        var stopped = await _h.PostAsync(r.ManagerUser, $"{Repeats}/{rule}/stop", new { }, Ct);
        Assert.True(stopped.Status == HttpStatusCode.OK, stopped.Body);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_recurrence_runs where recurrence_id = $1 and error_key is not null", rule));
    }

    [Trait("Requirement", "FR-HRM-TFA-08")]
    [Fact]
    public async Task FR_HRM_TFA_08_only_a_job_queues_work_that_runs_as_another_person()
    {
        var r = await TaskRig.CreateAsync(_h);
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        var queue = scope.ServiceProvider.GetRequiredService<IJobRequests>();
        var parameters = JsonSerializer.SerializeToElement(new { recurrence_id = Guid.CreateVersion7(), day = "2026-12-01" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.QueueForOwnerAsync(new JobRequest("hrm.task_recurrence_run", r.Org.Company, parameters, r.ManagerUser), null, Ct));
    }

    private async Task TemplateAsync(TaskRig r, string type, string code, object? evidence)
    {
        var made = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-templates", new { companyId = r.Org.Company, code, name = new { en = "Template " + code }, typeCode = type, title = "Night patrol", evidenceRules = evidence }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
    }

    private static object Rule(TaskRig r, Guid employee) => new
    {
        companyId = r.Org.Company, templateCode = "patrol", assignees = new[] { new { kind = "employee", id = employee } }, frequency = "daily",
        startsOn = Iso(r.Org.Today), dueAfterDays = 1, dueTime = "17:00", reviewerRule = "line_manager",
    };

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);
}
