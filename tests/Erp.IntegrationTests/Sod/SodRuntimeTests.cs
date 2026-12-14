using System.Net;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Sod;

/// <summary>
/// Segregation of duties at runtime (slice S1.63c Build items 13 and 17; FR-KRN-IAM-15, R-831): the second action by the same person on the same record is
/// refused with the rule named, on an approval route step and on a held change, and the refusal is recorded although the decision is rolled back. Runs on the
/// workflow rig's customer with document-scope rules of codes no other test uses, each ended when its test is done (a rule in force is enforced whatever the
/// licence, so none is needed here).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SodRuntimeTests(TenancyFixture fx) : IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _w = await ForAsync(fx);
        _w.H.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A document-scope block rule in force since yesterday, written as the rule service writes it.</summary>
    private async Task<Guid> RuleAsync(string left, string right)
    {
        var id = Guid.CreateVersion7();
        await _w.H.ExecAsync("""
            insert into iam.sod_rules (id, code, name_i18n, severity, scope, left_code, right_code, source, module_id, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Test rule","ur":"Test rule"}', 'block', 'document', $3, $4, 'tenant', 'kernel', $5, now(), $6, now(), $6)
            """, Ct, id, "t." + Guid.NewGuid().ToString("N")[..12], left, right, _w.H.Today.AddDays(-1), BaselineSeed.SystemUserId);
        return id;
    }

    private Task EndAsync(Guid rule) => _w.H.ExecAsync("update iam.sod_rules set valid_to = $2 where id = $1", Ct, rule, _w.H.Today);

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_a_person_who_asked_for_one_route_on_a_document_cannot_approve_another_route_on_it()
    {
        var admin = await _w.AdminAsync(Ct);
        var (person, other, requester) = (await _w.UserAsync(Ct, "approver", "business_user"), await _w.UserAsync(Ct, "approver"), await _w.UserAsync(Ct, "business_user"));
        var company = await _w.H.DefaultCompanyAsync(Ct);
        var document = Guid.CreateVersion7();
        await _w.MayDecideGuardedAsync(other, Ct);
        await _w.ActivateRouteAsync(admin, Guarded, Route(Step("one", UserApprover(other))), Ct);
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("one", UserApprover(person))), Ct);
        InstanceOf(await _w.StartAsync(person, Guarded, company, new { }, documentId: document, ct: Ct)); // request:test.guarded by the person
        var expense = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10" }, documentId: document, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(expense, Ct));
        var rule = await RuleAsync("request:" + Guarded, "approve:" + Expense);
        try
        {
            var refused = await _w.PostAsync(person, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Equal(SodCodes.ErrorConflict, refused.Text("title"));
            Assert.Equal("pending", await _w.TaskValueAsync<string>(task, "status", Ct)); // rolled back
            Assert.Equal(1L, await _w.H.ScalarAsync<long>(
                "select count(*) from iam.sod_findings where rule_id = $1 and user_id = $2 and kind = 'runtime' and outcome = 'refused' and object_id = $3 and object_type = $4",
                Ct, rule, person, document, Expense)); // recorded although the decision was rolled back

            // Another document: no conflict.
            var unrelated = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "10" }, ct: Ct));
            Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(person, $"/api/wf/tasks/{Assert.Single(await _w.OpenTasksAsync(unrelated, Ct))}/approve", new { }, Ct)).Status);
        }
        finally
        {
            await EndAsync(rule);
        }

        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(person, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status); // the rule ended: allowed
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task FR_KRN_IAM_15_the_creator_of_a_group_cannot_approve_a_held_member_of_it_and_another_administrator_can()
    {
        var (creator, asker, third) = (await _w.AdminAsync(Ct), await _w.AdminAsync(Ct), await _w.AdminAsync(Ct));
        var member = await _w.UserAsync(Ct);
        var created = await _w.PostAsync(creator, "/api/iam/user-groups", new { code = "sod" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Payroll desk", ur = "Payroll desk" } }, Ct);
        var group = created.Json.GetProperty("id").GetGuid();
        var sensitiveRole = await _w.H.RoleIdAsync("tenant_admin", Ct);
        await _w.H.ExecAsync("""
            insert into iam.user_group_roles (id, group_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'test', $4, now(), $5, now(), $5)
            """, Ct, Guid.CreateVersion7(), group, sensitiveRole, _w.H.Today.AddDays(-1), BaselineSeed.SystemUserId);
        var rule = await RuleAsync("create:iam.user_groups", "approve:iam.group.add_member");
        try
        {
            var held = await _w.PostAsync(asker, $"/api/iam/user-groups/{group}/members", new { userId = member }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, held.Status);
            var request = held.Json.GetProperty("requestId").GetGuid();
            var refused = await _w.PostAsync(creator, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Equal(SodCodes.ErrorConflict, refused.Text("title"));
            Assert.Equal("pending", await _w.H.ScalarAsync<string>("select status from iam.maker_checker_requests where id = $1", Ct, request));
            Assert.Equal(1L, await _w.H.ScalarAsync<long>("select count(*) from iam.sod_findings where rule_id = $1 and user_id = $2 and kind = 'runtime' and outcome = 'refused' and object_id = $3",
                Ct, rule, creator, group));
            Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(third, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct)).Status);
            Assert.Equal(1L, await _w.H.ScalarAsync<long>("select count(*) from iam.user_group_members where group_id = $1 and user_id = $2", Ct, group, member));
        }
        finally
        {
            await EndAsync(rule);
            await _w.H.ExecAsync("delete from iam.user_group_members where group_id = $1", Ct, group); // the member's administrator role is the test's, not the customer's
        }
    }
}
