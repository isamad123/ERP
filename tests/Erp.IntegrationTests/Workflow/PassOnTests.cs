using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>
/// G26, B110 (R-3925; FR-KRN-WFL-07, FR-XM-32): whom a waiting request can be passed on to is offered by the server, by the rule the change itself follows; the administrators' list names the task and says whether they may.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PassOnTests(TenancyFixture fx) : IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Answer> AskAsync(Guid user, Guid task, string search = "") => _w.GetAsync(user, $"/api/wf/tasks/{task}/people?search={Uri.EscapeDataString(search)}", Ct);

    private Task<string> NameAsync(Guid user) => _w.H.ScalarAsync<string>("select display_name from iam.users where id = $1", Ct, user);

    private async Task<bool> OfferedAsync(Guid by, Guid task, Guid person)
    {
        var answer = await AskAsync(by, task, await NameAsync(person));
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.EnumerateArray().Any(p => p.GetProperty("id").GetGuid() == person);
    }

    [Fact]
    public async Task B110_FR_KRN_WFL_07_FR_XM_32_the_people_offered_are_those_the_server_accepts_and_the_rest_is_refused()
    {
        var admin = await _w.AdminAsync(Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var (requester, approver, colleague, subject) = (await _w.UserAsync(Ct, "business_user", "approver"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "approver"));
        var (left, elsewhere, cannot) = (await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct), await _w.UserAsync(Ct, "auditor"));
        await _w.H.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, left);
        await _w.H.AssignAsync(elsewhere, await _w.H.RoleIdAsync("approver", Ct), await _w.H.CompanyAsync(Ct), _w.H.Today.AddDays(-1), null, Ct);
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("named", UserApprover(approver))), Ct);
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "50", employee = subject.ToString() }, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(instance, Ct));

        // The approver and an administrator of the company see the same offer; it and the change agree person by person.
        foreach (var by in new[] { approver, admin })
        {
            Assert.True(await OfferedAsync(by, task, colleague));
            foreach (var never in new[] { requester, subject, left, elsewhere, cannot, approver })
            {
                Assert.False(await OfferedAsync(by, task, never));
                var refused = await _w.PostAsync(by, $"/api/wf/tasks/{task}/reassign", new { toUserId = never, reason = "cover" }, Ct);
                Assert.True(refused.Status == HttpStatusCode.BadRequest, $"{never}: {refused.Body}");
            }
        }

        // Nobody else learns who could decide it: not who sent it, not who it is about, not another approver, not an administrator of another company.
        var foreign = await _w.UserAsync(Ct);
        await _w.H.AssignAsync(foreign, await _w.H.RoleIdAsync("tenant_admin", Ct), await _w.H.CompanyAsync(Ct), _w.H.Today.AddDays(-1), null, Ct);
        foreach (var stranger in new[] { requester, subject, colleague, foreign })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(stranger, task)).Status);
        }

        // Search: a part of the name, never a pattern.
        Assert.Empty((await AskAsync(approver, task, "%")).Json.EnumerateArray());

        // Passed on, with the reason in the history; the new person decides, and is asked again then.
        var passed = await _w.PostAsync(approver, $"/api/wf/tasks/{task}/reassign", new { toUserId = colleague, reason = "on leave" }, Ct);
        Assert.True(passed.Status == HttpStatusCode.OK, passed.Body);
        Assert.True((await AskAsync(admin, task)).Status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict);
        var moved = Assert.Single(await _w.OpenTasksAsync(instance, Ct));
        await _w.H.ExecAsync("delete from iam.user_roles where user_id = $1", Ct, colleague);
        Assert.NotEqual(HttpStatusCode.OK, (await _w.PostAsync(colleague, $"/api/wf/tasks/{moved}/approve", new { }, Ct)).Status);
        Assert.Equal("running", await _w.StatusAsync(instance, Ct));
    }

    [Fact]
    public async Task B110_FR_KRN_WFL_09_a_kind_with_its_own_right_offers_only_who_holds_that_too()
    {
        var admin = await _w.AdminAsync(Ct);
        var (requester, plain, entitled) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "approver"));
        await _w.MayDecideGuardedAsync(entitled, Ct);
        await _w.ActivateRouteAsync(admin, Guarded, Route(Step("named", UserApprover(admin))), Ct);
        var task = Assert.Single(await _w.OpenTasksAsync(InstanceOf(await _w.StartAsync(requester, Guarded, await _w.H.DefaultCompanyAsync(Ct), new { }, ct: Ct)), Ct));
        Assert.True(await OfferedAsync(admin, task, entitled));
        Assert.False(await OfferedAsync(admin, task, plain));
    }

    [Fact]
    public async Task B110_FR_ADM_USR_03_the_administrators_list_names_the_task_to_pass_on_and_never_offers_a_request_about_themselves()
    {
        var (admin, concerned) = (await _w.AdminAsync(Ct), await _w.AdminAsync(Ct));
        var (requester, approver, colleague) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "approver"));
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("named", UserApprover(approver))), Ct);
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "7", employee = concerned.ToString() }, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(instance, Ct));

        async Task<System.Text.Json.JsonElement> RowAsync(Guid by) =>
            (await _w.GetAsync(by, "/api/wf/instances?limit=500", Ct)).Json.EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == instance);

        var row = await RowAsync(admin);
        Assert.True(row.GetProperty("canPassOn").GetBoolean());
        Assert.Equal(task, Assert.Single(row.GetProperty("waitingFor").EnumerateArray()).GetProperty("taskId").GetGuid());
        WebAnswers.Same("request-waiting", row, "status");
        var people = await AskAsync(admin, task, await NameAsync(colleague));
        WebAnswers.Same("pass-on-people", people.Json);

        // The ready-made administrator of one company does it for that company with this role alone (the reviewed line of build/role-pages-reviewed.txt).
        var local = await _w.UserAsync(Ct);
        await _w.H.AssignAsync(local, await _w.H.RoleIdAsync("company_admin", Ct), await _w.H.DefaultCompanyAsync(Ct), _w.H.Today.AddDays(-1), null, Ct);
        Assert.True((await RowAsync(local)).GetProperty("canPassOn").GetBoolean());
        Assert.Contains(colleague.ToString(), (await AskAsync(local, task, await NameAsync(colleague))).Body, StringComparison.Ordinal);

        // The administrator the request is about neither sees the button nor gets the list, nor passes it on.
        Assert.False((await RowAsync(concerned)).GetProperty("canPassOn").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(concerned, task)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _w.PostAsync(concerned, $"/api/wf/tasks/{task}/reassign", new { toUserId = colleague, reason = "x" }, Ct)).Status);

        // A task nobody could be found for is passed on by its administrator, too.
        await _w.H.ExecAsync("update wf.workflow_tasks set assignee_user_id = null where id = $1", Ct, task);
        var lost = Assert.Single((await RowAsync(admin)).GetProperty("waitingFor").EnumerateArray());
        Assert.Equal((task, System.Text.Json.JsonValueKind.Null), (lost.GetProperty("taskId").GetGuid(), lost.GetProperty("person").ValueKind));
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(admin, $"/api/wf/tasks/{task}/reassign", new { toUserId = colleague, reason = "nobody was found" }, Ct)).Status);
        Assert.False((await RowAsync(admin)).GetProperty("cannotAssign").GetBoolean());
    }
}
