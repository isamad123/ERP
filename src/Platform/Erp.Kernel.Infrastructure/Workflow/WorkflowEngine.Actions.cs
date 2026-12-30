using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Domain.Workflow;

namespace Erp.Kernel.Infrastructure.Workflow;

public sealed partial class WorkflowEngine
{
    /// <summary>
    /// Asks for the automated actions of the route at this point (FR-KRN-WFL-11, R-1702): each is an event in the request's own transaction, carried
    /// out and retried by the workers. Nothing here changes a task or the request.
    /// </summary>
    private static async Task RunActionsAsync(WorkflowWork work, Request request, string when, string? stepKey, CancellationToken ct)
    {
        foreach (var action in request.Route.Actions ?? [])
        {
            if (action.When != when || action.Step != stepKey
                || (action.Condition is not null && !ConditionEvaluator.Evaluate(action.Condition, request.Tested(), request.Fields)))
            {
                continue;
            }

            var instance = request.Instance;
            await work.HistoryAsync(instance.Id, null, "action_requested", work.Actor, null, new { action = action.Key, kind = action.Kind }, ct).ConfigureAwait(false);
            IReadOnlyList<Guid> recipients = [];
            if (action.Kind == ActionKinds.Notify)
            {
                if (action.UserId is { } user)
                {
                    recipients = [user];
                }
                else if (await ApproverResolution.RoleIdAsync(work, action.Role!, ct).ConfigureAwait(false) is { } role)
                {
                    recipients = await ApproverResolution.RoleHoldersAsync(work, role, instance.CompanyId, ApproverResolution.Today(work), ct).ConfigureAwait(false);
                }
            }

            var type = action.Kind switch
            {
                ActionKinds.Notify => WorkflowEvents.AutomationNotice,
                ActionKinds.Webhook => WorkflowEvents.AutomationWebhook,
                _ => WorkflowEvents.AutomationHandler,
            };
            await work.RaiseAsync(type, "wf.workflow_instance", instance.Id, new
            {
                instance_id = instance.Id,
                document_type = request.Type.Code,
                document_id = instance.DocumentId,
                company_id = instance.CompanyId,
                action = action.Key,
                code = action.Code,
                recipients,
                link = Link(request),
                confidential = request.Type.Confidential,
            }, ct).ConfigureAwait(false);
        }
    }
}
