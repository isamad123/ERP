#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Net;
using Erp.Hrm.Contracts.Attendance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// The notices and reminders of field tasks (slice S1.67b item 11; FR-HRM-TFA-18, -50, -61, NTF-02, NTF-10; R-1050, R-1051): an assignment, a reassignment, a comment and a
/// review outcome reach the right people through the notification consumer in their language with the task number and title only; the hourly job reminds and escalates once
/// each after the company's set hours (unset: no reminder) and waits while the assignee is on approved leave; nothing carries a position, a comment text or an evidence file.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskNoticeTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<Guid, List<ApprovedLeaveDay>> Leave = new();
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "tntc");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class LeaveDouble : IApprovedLeaveDays
    {
        public Task<IReadOnlyList<ApprovedLeaveDay>> ForAsync(Guid employmentId, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovedLeaveDay>>([.. Leave.GetValueOrDefault(employmentId, []).Where(d => d.Date >= firstDay && d.Date <= lastDay)]);
    }

    private async Task DispatchAsync(JobRig rig)
    {
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 20; pass++)
        {
            var outcomes = await dispatcher.DispatchOnceAsync(_h.Code, Ct);
            Assert.All(outcomes, o => Assert.True(o.Error is null, o.Error));
            if (outcomes.Count == 0)
            {
                break;
            }
        }
    }

    private Task<long> ItemsAsync(Guid user, string titleStart) =>
        _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and title like $2", Ct, user, titleStart + "%");

    private async Task SetAsync(Guid company, string key, object value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "task test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private Task<string> NoAsync(Guid task) => _h.ScalarAsync<string>("select task_no from hrm.tasks where id = $1", Ct, task);

    private Task<long> RaisedAsync(Guid task, string kind) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, "hrm.task.notice." + kind, task);

    [Trait("Requirement", "FR-HRM-TFA-61")]
    [Fact]
    public async Task FR_HRM_TFA_61_an_assignment_a_reassignment_a_comment_and_a_review_outcome_reach_the_right_people_with_no_text_of_the_work()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        var no = await NoAsync(task);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);

        // Assigned: the assignee only, with the number and the title.
        var item = await _h.ScalarAsync<string>("select title || '|' || body from ntf.in_app_items where user_id = $1 and title like 'New task%'", Ct, r.EmployeeUser);
        Assert.StartsWith("New task " + no, item, StringComparison.Ordinal);
        Assert.Contains("Inspect the meter", item, StringComparison.Ordinal);
        Assert.Equal(0L, await ItemsAsync(r.ManagerUser, "New task"));

        // A comment for everyone reaches the manager (not its author) and carries no words of the comment; a note for reviewers never reaches the assignee.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "The meter is behind a locked door", visibility = "all" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "Private note about this employee", visibility = "reviewers" }, Ct)).Status);
        await DispatchAsync(rig);
        Assert.Equal(1L, await ItemsAsync(r.ManagerUser, "New comment on task " + no));
        Assert.Equal(0L, await ItemsAsync(r.EmployeeUser, "New comment"));
        Assert.DoesNotContain("locked door", await _h.ScalarAsync<string>("select string_agg(body, ' ') from ntf.in_app_items where user_id = $1", Ct, r.ManagerUser) ?? string.Empty, StringComparison.Ordinal);

        // Reassigned: the new assignee is told it is theirs, the previous one that it was given to someone else.
        var moved = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/reassign", new { fromEmploymentId = r.Employee, toEmploymentId = r.Colleague, reason = "Colleague is on site" }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        await DispatchAsync(rig);
        Assert.Equal(1L, await ItemsAsync(r.ColleagueUser, "New task " + no));
        Assert.Equal(1L, await ItemsAsync(r.EmployeeUser, "Task " + no + " was reassigned"));

        // A review outcome: approved reaches the assignee.
        await r.StartedAsync(r.ColleagueUser, task);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ColleagueUser, task, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "good" }, Ct)).Status);
        await DispatchAsync(rig);
        Assert.Equal(1L, await ItemsAsync(r.ColleagueUser, "Task " + no + " was approved"));

        // No notice of the task carries a position, a comment or a file (ids, codes, the number, the title and the due date only).
        var payloads = await _h.ScalarAsync<string>("select string_agg(payload::text, ' ') from hrm.outbox_messages where event_type like 'hrm.task.notice.%'", Ct) ?? string.Empty;
        Assert.All(new[] { "latitude", "longitude", "position", "locked door", "Private note", "file", "evidence" }, w => Assert.DoesNotContain(w, payloads, StringComparison.OrdinalIgnoreCase));
    }

    [Trait("Requirement", "FR-HRM-TFA-18")]
    [Trait("Requirement", "FR-HRM-TFA-50")]
    [Fact]
    public async Task FR_HRM_TFA_18_reminders_and_escalations_go_once_after_the_set_hours_and_unset_hours_send_none_but_the_overdue_notice()
    {
        var r = await TaskRig.CreateAsync(_h);
        var company = r.Org.Company;
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee); // due two days after it is given
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();

        async Task RunAsync()
        {
            await rig.QueueAsync("hrm.task_reminders", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        // Unset: three hours pass and nothing is raised.
        _h.Clock.Advance(TimeSpan.FromHours(3));
        await RunAsync();
        Assert.Equal(0L, await RaisedAsync(task, "ack_reminder"));

        await SetAsync(company, "hrm.tfa.ack_reminder_hours", 2);
        await SetAsync(company, "hrm.tfa.ack_escalation_hours", 5);
        await SetAsync(company, "hrm.tfa.deadline_reminder_hours", 12);
        await RunAsync();
        Assert.Equal(1L, await RaisedAsync(task, "ack_reminder"));
        Assert.Equal(0L, await RaisedAsync(task, "ack_escalation"));
        Assert.Equal(r.EmployeeUser.ToString(), await _h.ScalarAsync<string>("select payload->>'user_id' from hrm.outbox_messages where event_type = 'hrm.task.notice.ack_reminder' and aggregate_id = $1", Ct, task));
        await RunAsync();
        Assert.Equal(1L, await RaisedAsync(task, "ack_reminder")); // once

        // Two hours more: the person who assigned it (also the employee's line manager) is told once.
        _h.Clock.Advance(TimeSpan.FromHours(2));
        await RunAsync();
        await RunAsync();
        Assert.Equal(1L, await RaisedAsync(task, "ack_escalation"));
        Assert.Equal(r.ManagerUser.ToString(), await _h.ScalarAsync<string>("select payload->>'user_id' from hrm.outbox_messages where event_type = 'hrm.task.notice.ack_escalation' and aggregate_id = $1", Ct, task));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.task_reminders where task_id = $1", Ct, task));
        Assert.Equal("assigned", await r.StatusAsync(task)); // nothing was reassigned, cancelled or approved by the job

        // Acknowledged: 37 hours after it was given the deadline reminder goes; after the due time the assignee and the supervisor are told, once.
        await r.StartedAsync(r.EmployeeUser, task);
        _h.Clock.Advance(TimeSpan.FromHours(32));
        await RunAsync();
        Assert.Equal(1L, await RaisedAsync(task, "deadline_reminder"));
        _h.Clock.Advance(TimeSpan.FromHours(13));
        await RunAsync();
        await RunAsync();
        Assert.Equal(1L, await RaisedAsync(task, "overdue"));
        Assert.Equal(1L, await RaisedAsync(task, "overdue_escalation"));
        Assert.Equal(0L, await RaisedAsync(task, "deadline_reminder") - 1);

        // The notices arrive in the people's inbox.
        await using var dispatch = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(dispatch);
        var no = await NoAsync(task);
        Assert.Equal(1L, await ItemsAsync(r.EmployeeUser, "Task " + no + " is overdue"));
        Assert.Equal(1L, await ItemsAsync(r.ManagerUser, "Task " + no + " is overdue"));
    }

    [Trait("Requirement", "FR-HRM-NTF-10")]
    [Fact]
    public async Task FR_HRM_NTF_10_a_reminder_waits_while_the_assignee_is_on_approved_leave_and_goes_on_the_next_run_after_it()
    {
        var r = await TaskRig.CreateAsync(_h);
        await SetAsync(r.Org.Company, "hrm.tfa.ack_reminder_hours", 1);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        _h.Clock.Advance(TimeSpan.FromHours(2));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
        Leave[r.Employee] = [new ApprovedLeaveDay(today, Guid.CreateVersion7(), 1m, "full")];
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var onLeave = rig.Worker(extra: s =>
        {
            s.RemoveAll<IApprovedLeaveDays>();
            s.AddSingleton<IApprovedLeaveDays, LeaveDouble>();
        });
        await rig.QueueAsync("hrm.task_reminders", ct: Ct);
        await rig.RunUntilIdleAsync(onLeave, Ct);
        Assert.Equal(0L, await RaisedAsync(task, "ack_reminder")); // not on leave: waits, and is not recorded as raised
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.task_reminders where task_id = $1", Ct, task));

        Leave.Remove(r.Employee, out _);
        await rig.QueueAsync("hrm.task_reminders", ct: Ct);
        await rig.RunUntilIdleAsync(onLeave, Ct);
        Assert.Equal(1L, await RaisedAsync(task, "ack_reminder"));
    }
}
