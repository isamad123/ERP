using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>The in-process reassignment of one task (<see cref="IWorkflowTaskHandover"/>, slice S1.43): the engine's own reassign with its checks; a refusal is its key.</summary>
internal sealed class WorkflowTaskHandover(IWorkflowInbox inbox) : IWorkflowTaskHandover
{
    public async Task<string?> ReassignAsync(Guid taskId, Guid toUserId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            await inbox.ReassignAsync(taskId, new ReassignRequest(toUserId, reason), cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (WorkflowException e)
        {
            return e.ErrorKey;
        }
        catch (KeyNotFoundException)
        {
            return "errors.data.not_found"; // the task (or the person) is not found for the acting user (a key, never an English message: review S1.43 finding 18)
        }
    }
}
