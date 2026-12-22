using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>Automated actions of an approval route (FR-KRN-WFL-11, R-1702): asked for when the route passes a point, carried out by the workers, and never a decision.</summary>
public sealed class WorkflowActionTests(TenancyFixture fx) : IClassFixture<TenancyFixture>, IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string WithActions(string route, params string[] actions) => route[..^1] + $", \"actions\": [{string.Join(", ", actions)}]}}";

    private Task<long> EventsAsync(Guid instance, string type) =>
        _w.H.ScalarAsync<long>("select count(*) from wf.outbox_messages where aggregate_id = $1 and event_type = $2", Ct, instance, type);

    private async Task DispatchAsync(EventDispatcher dispatcher)
    {
        foreach (var outcome in await dispatcher.DispatchOnceAsync(_w.H.Code, Ct))
        {
            Assert.True(outcome.Error is null, outcome.Error);
        }
    }

    [Fact]
    public async Task FR_KRN_WFL_11_actions_are_asked_for_at_their_points_and_a_failing_one_changes_nothing_and_is_tried_again()
    {
        var admin = await _w.AdminAsync(Ct);
        var (requester, approver, watcher) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct));
        var role = await _w.DecidingRoleAsync(Ct, watcher);
        var route = WithActions(Route(Step("first", UserApprover(approver))),
            $$"""{"key": "told", "when": "submitted", "kind": "notify", "role": "{{role.Code}}"}""",
            """{"key": "flag", "when": "step_approved", "step": "first", "kind": "handler", "code": "test.flag"}""",
            """{"key": "hook", "when": "approved", "kind": "webhook", "condition": {"field": "amount", "op": "gt", "value": 100}}""",
            """{"key": "refused", "when": "rejected", "kind": "webhook"}""");
        await _w.ActivateRouteAsync(admin, Expense, route, Ct);
        var document = Guid.CreateVersion7();
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "500.00" }, documentId: document, ct: Ct));

        Assert.Equal(1L, await EventsAsync(instance, "kernel.workflow.automation_notice"));
        Assert.Contains(watcher.ToString(), await _w.H.ScalarAsync<string>("select payload::text from wf.outbox_messages where aggregate_id = $1 and event_type = 'kernel.workflow.automation_notice'", Ct, instance), StringComparison.Ordinal);
        Assert.Equal(0L, await EventsAsync(instance, "kernel.workflow.automation_handler"));

        TestActionHandler.FailuresLeft[document] = 1;
        var decided = await _w.PostAsync(approver, $"/api/wf/tasks/{Assert.Single(await _w.OpenTasksAsync(instance, Ct))}/approve", new { }, Ct);
        Assert.Equal("approved", decided.Text("status"));
        Assert.Equal(1L, await EventsAsync(instance, "kernel.workflow.automation_handler"));
        Assert.Equal(1L, await EventsAsync(instance, "kernel.workflow.automation_webhook")); // approved over the threshold; the rejected action did not run

        await using var rig = await JobRig.ForExistingAsync(fx, _w.H.Code, _w.H.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        await dispatcher.DispatchOnceAsync(_w.H.Code, Ct);
        Assert.DoesNotContain(TestActionHandler.Ran, r => r.DocumentId == document);
        Assert.Equal("approved", await _w.StatusAsync(instance, Ct));

        _w.H.Clock.Advance(TimeSpan.FromHours(2));
        await DispatchAsync(dispatcher);
        var ran = Assert.Single(TestActionHandler.Ran, r => r.DocumentId == document);
        Assert.Equal(("flag", instance), (ran.ActionKey, ran.InstanceId));
    }

    [Fact]
    public async Task FR_KRN_WFL_11_a_route_with_an_action_nothing_can_carry_out_is_refused()
    {
        var admin = await _w.AdminAsync(Ct);
        var approver = await _w.UserAsync(Ct, "approver");
        var definition = await _w.DefinitionIdAsync(Expense, Ct);
        var step = Route(Step("first", UserApprover(approver)));
        async Task<Answer> DraftAsync(string action) => await _w.PostAsync(admin, $"/api/wf/definitions/{definition}/versions", $$"""{"route": {{WithActions(step, action)}}}""", Ct);

        Assert.Contains("errors.workflow.action_step_invalid", (await DraftAsync("""{"key": "a", "when": "step_approved", "step": "other", "kind": "webhook"}""")).Body, StringComparison.Ordinal);
        Assert.Contains("errors.workflow.action_invalid", (await DraftAsync("""{"key": "a", "when": "approved", "kind": "notify"}""")).Body, StringComparison.Ordinal);

        var draft = await DraftAsync("""{"key": "a", "when": "approved", "kind": "handler", "code": "nothing.does_this"}""");
        Assert.Equal(HttpStatusCode.Created, draft.Status);
        var refused = await _w.PostAsync(admin, $"/api/wf/versions/{draft.Json.GetProperty("id").GetGuid()}/activate", new { rowVersion = 1 }, Ct);
        Assert.Contains("errors.workflow.action_unavailable", refused.Body, StringComparison.Ordinal);
    }
}
