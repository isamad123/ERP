using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>G26, B109 (R-3921): the page of approval routes says the limit in force, so the answer carries the setting, never a number of its own.</summary>
[Collection(TenancyGroup.Name)]
public sealed class StandardTimeLimitTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Setting = "/api/cfg/settings/wf.escalation.default_working_days";

    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task B109_FR_KRN_WFL_01_the_route_answers_the_standard_limit_of_the_customer_and_of_each_company_with_its_own()
    {
        var admin = await _w.AdminAsync(Ct);
        var approver = await _w.UserAsync(Ct, "approver");
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("a", UserApprover(approver))), Ct);
        var definition = await _w.DefinitionIdAsync(Expense, Ct);
        async Task<JsonElement> LimitAsync()
        {
            var detail = await _w.GetAsync(admin, $"/api/wf/definitions/{definition}", Ct);
            Assert.Equal(HttpStatusCode.OK, detail.Status);
            return detail.Json.GetProperty("standardLimit").Clone();
        }

        var shipped = (await LimitAsync()).GetProperty("workingDays").GetInt32();
        var company = await _w.H.CompanyAsync(Ct);
        try
        {
            await PutAsync(admin, new { layer = "tenant", value = shipped + 2, reason = "longer" });
            await PutAsync(admin, new { layer = "company", scopeId = company, value = shipped + 5, reason = "longer here" });
            var both = await LimitAsync();
            Assert.Equal(shipped + 2, both.GetProperty("workingDays").GetInt32());
            var own = Assert.Single(both.GetProperty("companies").EnumerateArray());
            Assert.Equal((company, shipped + 5), (own.GetProperty("companyId").GetGuid(), own.GetProperty("workingDays").GetInt32()));
            WebAnswers.Same("route-standard-limit", both);

            // A company set to the same limit as the customer is not named.
            await PutAsync(admin, new { layer = "company", scopeId = company, value = shipped + 2, reason = "as everybody" });
            Assert.Empty((await LimitAsync()).GetProperty("companies").EnumerateArray());
        }
        finally
        {
            await _w.H.ExecAsync("delete from cfg.setting_values where setting_key = 'wf.escalation.default_working_days'", Ct);
        }

        // The kinds of document say which of them never pass to anybody else (R-1209).
        var types = await _w.GetAsync(admin, "/api/wf/document-types", Ct);
        Assert.All(types.Json.EnumerateArray(), t => Assert.True(t.TryGetProperty("confidential", out _)));
    }

    private async Task PutAsync(Guid admin, object body)
    {
        var put = await _w.PutAsync(admin, Setting, body, Ct);
        Assert.True(put.Status == HttpStatusCode.OK, put.Body);
    }
}
