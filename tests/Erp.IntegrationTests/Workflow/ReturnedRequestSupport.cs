using System.Net;
using Erp.IntegrationTests.Access;

namespace Erp.IntegrationTests.Workflow;

/// <summary>
/// S1.99 (R-3123): a request that was sent back to its sender is cancelled by an administrator, through the pages' own addresses. Every module calls it with a request of its own kind, so a handler that
/// refuses the end of a returned request is found.
/// </summary>
internal static class ReturnedRequestSupport
{
    public static Task<Guid> OpenTaskAsync(AccessHarness h, Guid instance, CancellationToken ct) =>
        h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", ct, instance);

    /// <summary>Sends the request back as <paramref name="approver"/>, then cancels it as an administrator, who is offered the button for it.</summary>
    public static async Task ReturnThenCancelAsync(AccessHarness h, Guid approver, Guid instance, CancellationToken ct)
    {
        var returned = await h.PostAsync(approver, $"/api/wf/tasks/{await OpenTaskAsync(h, instance, ct)}/return", new { comment = "Look at it again" }, ct);
        Assert.True(returned.Status == HttpStatusCode.OK, returned.Body);
        Assert.Equal("returned", await h.ScalarAsync<string>("select status from wf.workflow_instances where id = $1", ct, instance));

        var admin = await h.UserAsync(ct, null, "tenant_admin");
        var listed = await h.GetAsync(admin, "/api/wf/instances?status=returned&limit=500", ct);
        Assert.True(Assert.Single(listed.Json.EnumerateArray(), i => i.GetProperty("id").GetGuid() == instance).GetProperty("canCancel").GetBoolean());
        var cancelled = await h.PostAsync(admin, $"/api/wf/instances/{instance}/cancel", new { reason = "Nobody needs it any more" }, ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal("cancelled", await h.ScalarAsync<string>("select status from wf.workflow_instances where id = $1", ct, instance));
    }
}
