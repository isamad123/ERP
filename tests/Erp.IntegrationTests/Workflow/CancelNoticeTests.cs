using System.Net;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using static Erp.IntegrationTests.Workflow.WorkflowRig;

namespace Erp.IntegrationTests.Workflow;

/// <summary>
/// Who is told what when a request ends without a decision (S1.99, R-3122; FR-ADM-USR-03, HRM-NTF-02): the request is cancelled or withdrawn through its address, the real event goes through the real
/// notice consumer, and each person's own message is read. The sender hears that it was theirs and where the reason stands; whoever it waited for hears that nothing is left to do.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CancelNoticeTests(TenancyFixture fx) : IAsyncLifetime
{
    private WorkflowRig _w = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _w = await ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task DispatchAsync(Guid instance)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _w.H.Code, _w.H.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 60 && await _w.H.ScalarAsync<long>(
            "select count(*) from wf.outbox_messages where aggregate_id = $1 and event_type = 'kernel.workflow.instance_completed' and published_at is null", Ct, instance) > 0; pass++)
        {
            await dispatcher.DispatchOnceAsync(_w.H.Code, Ct);
        }
    }

    /// <summary>The messages of a person about the end of a request: event and address (the message that a request waited for them is left out).</summary>
    private Task<string> ToldAsync(Guid user) => _w.H.ScalarAsync<string>(
        "select coalesce(string_agg(event_code || ' ' || link, '|' order by event_code), '') from ntf.in_app_items where user_id = $1 and event_code like '%cancelled'", Ct, user);

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    [Trait("Requirement", "FR-HRM-NTF-02")]
    public async Task FR_ADM_USR_03_S199_a_cancelled_request_tells_its_sender_the_person_it_is_about_and_whoever_it_waited_for_each_in_their_own_words()
    {
        var admin = await _w.AdminAsync(Ct);
        var (requester, subject, first, second) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct), await _w.UserAsync(Ct));
        var (_, queue) = await _w.DecidingRoleAsync(Ct, first, second);
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("one", RoleApprover(queue))), Ct);
        var document = Guid.CreateVersion7();
        var instance = InstanceOf(await _w.StartAsync(requester, Expense, await _w.H.DefaultCompanyAsync(Ct), new { amount = "1" }, [subject], document, ct: Ct));
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(admin, $"/api/wf/instances/{instance}/cancel", new { reason = "Sent twice" }, Ct)).Status);
        await DispatchAsync(instance);

        Assert.Equal($"workflow.own_request_cancelled /sent-requests/{instance}", await ToldAsync(requester));
        Assert.Equal($"workflow.request_about_cancelled /test/expenses/{document}", await ToldAsync(subject));
        Assert.Equal($"workflow.request_cancelled /test/expenses/{document}", await ToldAsync(first)); // both could have taken it from the queue
        Assert.Equal($"workflow.request_cancelled /test/expenses/{document}", await ToldAsync(second));
        Assert.Equal(string.Empty, await ToldAsync(admin)); // nobody is told what they did themselves
        Assert.Equal("Your request was cancelled", await _w.H.ScalarAsync<string>("select title from ntf.in_app_items where user_id = $1 and event_code = 'workflow.own_request_cancelled'", Ct, requester));

        // Where the message leads, the sender finds the reason.
        var own = await _w.GetAsync(requester, $"/api/wf/instances/{instance}", Ct);
        Assert.Contains("Sent twice", own.Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_withdrawn_request_tells_the_approver_only_and_a_cancelled_returned_one_its_sender_only()
    {
        var admin = await _w.AdminAsync(Ct);
        var (requester, approver) = (await _w.UserAsync(Ct, "business_user"), await _w.UserAsync(Ct, "approver"));
        await _w.ActivateRouteAsync(admin, Expense, Route(Step("one", UserApprover(approver))), Ct);
        var company = await _w.H.DefaultCompanyAsync(Ct);

        var withdrawn = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "1" }, ct: Ct));
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(requester, $"/api/wf/instances/{withdrawn}/withdraw", new { }, Ct)).Status);
        await DispatchAsync(withdrawn);
        Assert.Equal(string.Empty, await ToldAsync(requester));
        Assert.StartsWith("workflow.request_cancelled ", await ToldAsync(approver), StringComparison.Ordinal);

        var returned = InstanceOf(await _w.StartAsync(requester, Expense, company, new { amount = "2" }, ct: Ct));
        var task = Assert.Single(await _w.OpenTasksAsync(returned, Ct));
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(approver, $"/api/wf/tasks/{task}/return", new { comment = "Which trip?" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _w.PostAsync(admin, $"/api/wf/instances/{returned}/cancel", new { reason = "Left open" }, Ct)).Status);
        await DispatchAsync(returned);
        Assert.Equal($"workflow.own_request_cancelled /sent-requests/{returned}", await ToldAsync(requester));
        Assert.DoesNotContain("|", await ToldAsync(approver), StringComparison.Ordinal); // it did not wait for them any more: still the one message of before
    }
}
