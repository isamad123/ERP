using System.Net;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Tasks;

/// <summary>A customer's tightening of the task status model (FR-KRN-MET-30, R-1703): a move switched off or a text made compulsory, never a move added.</summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskStatusModelTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Path = "/api/cfg/status-models/hrm.task";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "tsm");
        await fx.SetClaimAsync(_h.Code, "addons", new JsonArray("mobile.apps"), Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Rule(string action, string from, bool removed = false, bool reason = false, bool comment = false) =>
        new { action, from, removed, reasonRequired = reason, commentRequired = comment };

    [Fact]
    public async Task FR_KRN_MET_30_a_move_switched_off_or_a_text_made_compulsory_is_enforced_and_fixed_moves_and_dead_ends_are_refused()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();

        var model = await _h.GetAsync(admin, Path, Ct);
        Assert.True(model.Status == HttpStatusCode.OK, model.Body);
        Assert.Contains(model.Json.GetProperty("transitions").EnumerateArray(), t => t.GetProperty("action").GetString() == "approve" && t.GetProperty("fixed").GetBoolean());

        async Task<Answer> SetAsync(params object[] rules) => await _h.PutAsync(admin, Path, new { rules }, Ct);
        Assert.Contains("errors.metadata.status_rule_fixed", (await SetAsync(Rule("approve", "submitted", removed: true))).Body, StringComparison.Ordinal);
        Assert.Contains("errors.metadata.status_rule_unknown", (await SetAsync(Rule("start", "completed", removed: true))).Body, StringComparison.Ordinal);
        Assert.Contains("errors.metadata.status_rule_dead_end", (await SetAsync(Rule("acknowledge", "assigned", removed: true), Rule("hold", "assigned", removed: true), Rule("cancel", "assigned", removed: true))).Body, StringComparison.Ordinal);

        Assert.Contains("errors.metadata.status_rule_no_text", (await SetAsync(Rule("start", "acknowledged", comment: true))).Body, StringComparison.Ordinal);

        var saved = await SetAsync(Rule("cancel", "assigned", removed: true), Rule("acknowledge", "assigned", comment: true));
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var task = await r.AssignedAsync(type, r.Employee);
        var cancel = await r.ActAsync(r.ManagerUser, task, "cancel", new { reason = "no longer needed" });
        Assert.NotEqual(HttpStatusCode.OK, cancel.Status);
        Assert.Equal("assigned", await r.StatusAsync(task));

        var silent = await r.ActAsync(r.EmployeeUser, task, "acknowledge");
        Assert.Contains("errors.hrm.task.comment_required", silent.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "acknowledge", new { comment = "seen" })).Status);

        // Taking the rules away restores the module's model.
        Assert.Equal(HttpStatusCode.OK, (await SetAsync()).Status);
        var other = await r.AssignedAsync(type, r.Employee);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ManagerUser, other, "cancel", new { reason = "no longer needed" })).Status);
    }

    [Fact]
    public async Task FR_KRN_MET_30_only_a_holder_of_the_right_reads_or_changes_the_rules()
    {
        var plain = await _h.UserAsync(Ct, null, "business_user");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, Path, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(plain, Path, new { rules = Array.Empty<object>() }, Ct)).Status);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, "/api/cfg/status-models/nothing", Ct)).Status);
    }
}
