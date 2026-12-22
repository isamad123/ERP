using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>The route simulator (FR-KRN-WFL-12, R-1700): it answers what the engine would do with a sample document and writes nothing.</summary>
public sealed class WorkflowSimulatorTests(TenancyFixture fx) : IClassFixture<TenancyFixture>, IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> RowsAsync() => _w.H.ScalarAsync<long>(
        "select (select count(*) from wf.workflow_instances) + (select count(*) from wf.workflow_tasks) + (select count(*) from wf.workflow_history)", Ct);

    private static JsonElement Body(Answer answer)
    {
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        using var doc = JsonDocument.Parse(answer.Body);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task FR_KRN_WFL_12_the_simulator_shows_who_would_decide_each_step_skips_what_the_values_do_not_meet_and_writes_nothing()
    {
        var admin = await _w.AdminAsync(Ct);
        var (requester, approver, second) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "approver"));
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var definition = await _w.DefinitionIdAsync(Expense, Ct);
        var route = Route(Step("first", UserApprover(approver)), Step("large", UserApprover(second), """{"field": "amount", "op": "gt", "value": 100}"""));
        var draft = await _w.PostAsync(admin, $"/api/wf/definitions/{definition}/versions", $$"""{"route": {{route}}}""", Ct);
        Assert.Equal(HttpStatusCode.Created, draft.Status);
        var version = Body(new Answer(HttpStatusCode.OK, draft.Body)).GetProperty("id").GetGuid();
        var before = await RowsAsync();

        var small = Body(await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, requesterUserId = requester, values = new { amount = "10" } }, Ct));
        Assert.True(small.GetProperty("approvable").GetBoolean());
        var steps = small.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(("assigned", "approver", approver), (steps[0].GetProperty("outcome").GetString()!, steps[0].GetProperty("via").GetString()!, steps[0].GetProperty("people")[0].GetProperty("userId").GetGuid()));
        Assert.Equal(("skipped", "condition_not_met"), (steps[1].GetProperty("outcome").GetString()!, steps[1].GetProperty("reason").GetString()!));

        var large = Body(await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, requesterUserId = requester, values = new { amount = "500" } }, Ct));
        Assert.Equal("assigned", large.GetProperty("steps")[1].GetProperty("outcome").GetString());

        // The requester never decides their own request (FR-XM-32): their step is skipped because a later one can still be decided.
        var own = Body(await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, requesterUserId = approver, values = new { amount = "500" } }, Ct));
        Assert.Equal(("skipped", "approver_excluded"), (own.GetProperty("steps")[0].GetProperty("outcome").GetString()!, own.GetProperty("steps")[0].GetProperty("reason").GetString()!));

        // Nothing left to decide it: stuck, never approved.
        var stuck = Body(await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, requesterUserId = approver, values = new { amount = "10" } }, Ct));
        Assert.False(stuck.GetProperty("approvable").GetBoolean());
        Assert.Equal("cannot_assign", stuck.GetProperty("steps")[0].GetProperty("outcome").GetString());

        Assert.Equal(before, await RowsAsync());
    }

    [Fact]
    public async Task FR_KRN_WFL_12_the_simulator_needs_the_right_to_change_routes_and_refuses_wrong_values()
    {
        var admin = await _w.AdminAsync(Ct);
        var approver = await _w.UserAsync(Ct, "approver");
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var version = await _w.ActivateRouteAsync(admin, Expense, Route(Step("a", UserApprover(approver))), Ct);

        var denied = await _w.PostAsync(approver, $"/api/wf/versions/{version}/simulate", new { companyId = company }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);

        var wrong = await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = company, values = new { nothing = 1 } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
        Assert.Contains("errors.workflow.values_invalid", wrong.Body, StringComparison.Ordinal);

        var unknown = await _w.PostAsync(admin, $"/api/wf/versions/{version}/simulate", new { companyId = Guid.CreateVersion7() }, Ct);
        Assert.Contains("errors.workflow.company_unknown", unknown.Body, StringComparison.Ordinal);
    }
}
