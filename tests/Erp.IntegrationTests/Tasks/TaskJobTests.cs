using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// The task jobs and consumers through the real worker (slice S1.67a Build items 3 and 6; FR-HRM-TFA-21, -23; R-1001, R-1005): approved tasks close by themselves only after the
/// company's set number of days (unset closes nothing), and an assignee who leaves has their open tasks flagged for reassignment, never reassigned by themselves.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskJobTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "tjob");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> ApprovedAsync(TaskRig r)
    {
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
        return task;
    }

    [Trait("Requirement", "FR-HRM-TFA-21")]
    [Fact]
    public async Task FR_HRM_TFA_21_approved_tasks_close_after_the_company_days_and_never_when_the_setting_is_unset()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await ApprovedAsync(r);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();

        // Unset: nothing closes, however long it waits.
        _h.Clock.Advance(TimeSpan.FromDays(30));
        await rig.QueueAsync("hrm.task_auto_close", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("completed", await r.StatusAsync(task));

        var set = await _h.PutAsync(admin, "/api/cfg/settings/hrm.tfa.auto_close_days", new { layer = "company", scopeId = r.Org.Company, value = 10, reason = "task test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var recent = await ApprovedAsync(r);
        await rig.QueueAsync("hrm.task_auto_close", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("closed|completed_archived", await _h.ScalarAsync<string>("select status || '|' || closure_reason from hrm.tasks where id = $1", Ct, task)); // approved 30 days ago
        Assert.Equal("completed", await r.StatusAsync(recent)); // approved just now
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1 and to_status = 'closed' and actor_user_id is null", Ct, task)); // the system closed it
    }

    [Trait("Requirement", "FR-HRM-TFA-23")]
    [Fact]
    public async Task FR_HRM_TFA_23_an_assignee_who_leaves_has_open_tasks_flagged_for_reassignment()
    {
        var r = await TaskRig.CreateAsync(_h);
        var open = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        var done = await ApprovedAsync(r);

        // The separation event as the employment writer raises it (the separation flow itself is S1.25b's).
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            values ($1, now(), 'hrm.employee_separated', 'hrm.employment', $2, jsonb_build_object('employmentId', $2::text, 'companyId', $3::text, 'separationDate', to_char(current_date, 'YYYY-MM-DD')), '{}'::jsonb)
            """, Ct, Guid.CreateVersion7(), r.Employee, r.Org.Company);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 20 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; pass++)
        {
        }

        Assert.True(await _h.ScalarAsync<bool>("select reassign_flagged_at is not null from hrm.tasks where id = $1", Ct, open));
        Assert.Equal("assigned", await r.StatusAsync(open)); // flagged, never reassigned or cancelled by itself
        Assert.False(await _h.ScalarAsync<bool>("select reassign_flagged_at is not null from hrm.tasks where id = $1", Ct, done));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.reassign_flagged' and aggregate_id = $1", Ct, open));
        var listed = await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}?companyId={r.Org.Company}", Ct);
        Assert.Contains("\"reassignFlagged\":true", listed.Body, StringComparison.Ordinal);
    }
}
