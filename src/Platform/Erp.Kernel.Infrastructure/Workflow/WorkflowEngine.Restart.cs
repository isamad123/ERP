using System.Data.Common;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>A returned request closed and a new one opened on the same document in the caller's transaction (<see cref="IWorkflowRestart"/>; slice S1.67a, review M1).</summary>
public sealed partial class WorkflowEngine : IWorkflowRestart
{
    public async Task<WorkflowStarted> RestartReturnedAsync(WorkflowStartRequest request, string reason, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = Trim(reason) ?? throw new WorkflowException("errors.workflow.reason_required");
        var work = Work(transaction);
        var type = catalog.Find(request.DocumentType) ?? throw new WorkflowException("errors.workflow.type_unknown");
        await LockDocumentAsync(work, type.Code, request.DocumentId, cancellationToken).ConfigureAwait(false);
        var instance = await work.OpenInstanceAsync(type.Code, request.DocumentId, cancellationToken).ConfigureAwait(false);
        if (instance is not { Status: "returned" } || instance.CompanyId != request.CompanyId
            || await LoadAsync(work, instance, cancellationToken).ConfigureAwait(false) is not { } returned)
        {
            throw new WorkflowException("errors.workflow.not_returned");
        }

        await CloseOthersAsync(work, returned, null, "cancelled", cancellationToken).ConfigureAwait(false);
        await work.ExecuteAsync("""
            update wf.workflow_instances set status = 'cancelled', completed_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
            """, cancellationToken, instance.Id, work.Now, work.Actor).ConfigureAwait(false);
        work.Change("wf.workflow_instances", instance.Id, instance.CompanyId, "status", ("status", "returned", "cancelled"));
        await work.HistoryAsync(instance.Id, null, "restarted", work.Actor, null, new { reason = text }, cancellationToken).ConfigureAwait(false);
        await work.FlushAsync(cancellationToken).ConfigureAwait(false);
        return await StartAsync(request, transaction, cancellationToken).ConfigureAwait(false);
    }
}
