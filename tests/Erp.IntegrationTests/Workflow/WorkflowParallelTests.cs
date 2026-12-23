using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>
/// Steps that several people decide together (FR-KRN-WFL-04, R-1701): all of them, or a number of them. Own-request and no-automatic-approval rules
/// hold for every approver (FR-XM-32).
/// </summary>
public sealed class WorkflowParallelTests(TenancyFixture fx) : IClassFixture<TenancyFixture>, IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Together(string key, string approver, string mode, int? quorum = null) =>
        Step(key, approver)[..^1] + $", \"mode\": \"{mode}\"" + (quorum is null ? "" : $", \"quorum\": {quorum}") + "}";

    private async Task<(Guid Admin, Guid Requester, Guid[] People, string Role)> PeopleAsync(int count)
    {
        var admin = await _w.AdminAsync(Ct);
        var requester = await _w.UserAsync(Ct, "business_user");
        var people = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            people[i] = await _w.UserAsync(Ct);
        }

        var role = await _w.DecidingRoleAsync(Ct, people);
        return (admin, requester, people, role.Code);
    }

    private async Task<Guid> TaskOfAsync(Guid instance, Guid user) =>
        await _w.H.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and assignee_user_id = $2 and status = 'pending'", Ct, instance, user);

    private Task<Answer> ApproveAsync(Guid user, Guid task) => _w.PostAsync(user, $"/api/wf/tasks/{task}/approve", new { }, Ct);

    [Fact]
    public async Task FR_KRN_WFL_04_every_approver_of_an_all_step_gets_a_task_and_the_request_waits_for_each_of_them()
    {
        var (admin, requester, people, role) = await PeopleAsync(2);
        await _w.ActivateRouteAsync(admin, Expense, Route(Together("board", RoleApprover(role), "all")), Ct);
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "10.00" }, ct: Ct));
        Assert.Equal(2, (await _w.OpenTasksAsync(instance, Ct)).Count);

        var first = await ApproveAsync(people[0], await TaskOfAsync(instance, people[0]));
        Assert.Equal("running", first.Text("status"));
        Assert.Equal("running", await _w.StatusAsync(instance, Ct));

        // Nobody can give two approvals: the other person's task cannot be passed to someone who has approved.
        var other = await TaskOfAsync(instance, people[1]);
        var passed = await _w.PostAsync(admin, $"/api/wf/tasks/{other}/reassign", new { toUserId = people[0], reason = "leave" }, Ct);
        Assert.Contains("errors.workflow.reassign_target_has_task", passed.Body, StringComparison.Ordinal);

        var last = await ApproveAsync(people[1], other);
        Assert.Equal("approved", last.Text("status"));
        Assert.Equal("approved", await _w.StatusAsync(instance, Ct));
    }

    [Fact]
    public async Task FR_KRN_WFL_04_a_quorum_step_ends_at_the_number_asked_and_closes_the_rest_while_one_rejection_ends_it()
    {
        var (admin, requester, people, role) = await PeopleAsync(3);
        await _w.ActivateRouteAsync(admin, Expense, Route(Together("board", RoleApprover(role), "quorum", 2)), Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);

        var instance = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10.00" }, ct: Ct));
        Assert.Equal(3, (await _w.OpenTasksAsync(instance, Ct)).Count);
        Assert.Equal("running", (await ApproveAsync(people[0], await TaskOfAsync(instance, people[0]))).Text("status"));
        Assert.Equal("approved", (await ApproveAsync(people[1], await TaskOfAsync(instance, people[1]))).Text("status"));
        Assert.Empty(await _w.OpenTasksAsync(instance, Ct));
        Assert.Equal("skipped", await _w.H.ScalarAsync<string>("select status from wf.workflow_tasks where instance_id = $1 and assignee_user_id = $2", Ct, instance, people[2]));

        var rejected = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10.00" }, ct: Ct));
        var answer = await _w.PostAsync(people[2], $"/api/wf/tasks/{await TaskOfAsync(rejected, people[2])}/reject", new { comment = "no" }, Ct);
        Assert.Equal("rejected", answer.Text("status"));
        Assert.Empty(await _w.OpenTasksAsync(rejected, Ct));
    }

    [Fact]
    public async Task FR_XM_32_WFL_04_a_quorum_that_cannot_be_reached_waits_for_an_administrator_and_is_never_approved()
    {
        var (admin, requester, people, role) = await PeopleAsync(2);
        var version = await _w.ActivateRouteAsync(admin, Expense, Route(Together("board", RoleApprover(role), "quorum", 3)), Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);

        var instance = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10.00" }, ct: Ct));
        var stuck = Assert.Single(await _w.OpenTasksAsync(instance, Ct));
        Assert.Contains("quorum_unreachable", string.Join(' ', (await _w.HistoryAsync(instance, Ct)).Select(h => h.Details)), StringComparison.Ordinal);

        // An administrator gives it to one person: one approval of three is not enough, so it waits again.
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(admin, $"/api/wf/tasks/{stuck}/reassign", new { toUserId = people[0], reason = "stand in" }, Ct)).Status);
        Assert.Equal("running", (await ApproveAsync(people[0], await TaskOfAsync(instance, people[0]))).Text("status"));
        Assert.Single(await _w.OpenTasksAsync(instance, Ct));
        Assert.Equal("running", await _w.StatusAsync(instance, Ct));

        var simulated = await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, requesterUserId = requester }, Ct);
        Assert.False(simulated.Json.GetProperty("approvable").GetBoolean());
        var step = simulated.Json.GetProperty("steps")[0];
        Assert.Equal(("cannot_assign", "quorum_unreachable", "quorum", 3), (step.GetProperty("outcome").GetString()!, step.GetProperty("reason").GetString()!, step.GetProperty("mode").GetString()!, step.GetProperty("quorum").GetInt32()));
    }

    [Fact]
    public async Task FR_KRN_WFL_04_a_returned_request_needs_every_approval_again()
    {
        var (admin, requester, people, role) = await PeopleAsync(2);
        await _w.ActivateRouteAsync(admin, Expense, Route(Together("board", RoleApprover(role), "all")), Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var document = Guid.CreateVersion7();
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10.00" }, documentId: document, ct: Ct));
        await ApproveAsync(people[0], await TaskOfAsync(instance, people[0]));
        await _w.PostAsync(people[1], $"/api/wf/tasks/{await TaskOfAsync(instance, people[1])}/return", new { comment = "fix it" }, Ct);

        var again = await _w.PostAsync(requester, "/test/wf/resubmit", new { documentType = Expense, documentId = document, companyId = company, values = new { amount = "10.00" } }, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal("running", (await ApproveAsync(people[0], await TaskOfAsync(instance, people[0]))).Text("status"));
        Assert.Equal("approved", (await ApproveAsync(people[1], await TaskOfAsync(instance, people[1]))).Text("status"));
    }

    [Fact]
    public async Task FR_KRN_WFL_04_a_route_is_refused_when_the_number_makes_no_sense()
    {
        var (admin, _, people, role) = await PeopleAsync(1);
        var definition = await _w.DefinitionIdAsync(Expense, Ct);
        async Task<string> TryAsync(string step) => (await _w.PostAsync(admin, $"/api/wf/definitions/{definition}/versions", $$"""{"route": {{Route(step)}}}""", Ct)).Body;

        Assert.Contains("errors.workflow.step_quorum_invalid", await TryAsync(Together("a", RoleApprover(role), "quorum", 1)), StringComparison.Ordinal);
        Assert.Contains("errors.workflow.step_quorum_invalid", await TryAsync(Together("a", RoleApprover(role), "all", 2)), StringComparison.Ordinal);
        Assert.Contains("errors.workflow.step_mode_invalid", await TryAsync(Together("a", RoleApprover(role), "most")), StringComparison.Ordinal);
        Assert.Contains("errors.workflow.step_quorum_one_person", await TryAsync(Together("a", UserApprover(people[0]), "quorum", 2)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_WFL_04_S174c_review_M3_a_person_taken_off_the_role_no_longer_counts_towards_the_step()
    {
        var (admin, requester, people, role) = await PeopleAsync(3);
        await _w.ActivateRouteAsync(admin, Expense, Route(Together("board", RoleApprover(role), "quorum", 2)), Ct);
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "10.00" }, ct: Ct));
        var task = await TaskOfAsync(instance, people[0]);

        // They keep the general right to decide through another role; only the step's role ends.
        await _w.DecidingRoleAsync(Ct, people[0]);
        await using (var c = await _w.H.OwnerAsync(null, Ct))
        {
            await Access.AccessHarness.ExecAsync(c, "update iam.user_roles set valid_to = $3 where user_id = $1 and role_id = (select id from iam.roles where code = $2)", Ct, people[0], role, _w.H.Today);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await ApproveAsync(people[0], task)).Status);
        Assert.Equal("running", await _w.StatusAsync(instance, Ct));
    }

    [Fact]
    public async Task FR_KRN_WFL_04_S174c_review_L8_one_named_person_as_the_fallback_of_a_quorum_step_is_refused()
    {
        var (admin, _, people, role) = await PeopleAsync(1);
        var definition = await _w.DefinitionIdAsync(Expense, Ct);
        var step = Together("a", RoleApprover(role), "quorum", 2)[..^1] + $", \"fallback\": {UserApprover(people[0])}}}";
        var answer = await _w.PostAsync(admin, $"/api/wf/definitions/{definition}/versions", $$"""{"route": {{Route(step)}}}""", Ct);
        Assert.Contains("errors.workflow.step_quorum_one_person", answer.Body, StringComparison.Ordinal);
    }
}
