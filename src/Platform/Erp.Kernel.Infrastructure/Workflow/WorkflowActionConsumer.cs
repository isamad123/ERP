using System.Data.Common;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>
/// Carries out the module actions a route asked for (FR-KRN-WFL-11). A failure, or an action no installed module offers, is left to the event
/// dispatcher's retry and dead letter; the request itself is never touched.
/// </summary>
public sealed class WorkflowActionConsumer(IEnumerable<IWorkflowActionHandler> handlers) : IEventConsumer
{
    public const string ConsumerName = "wf.automation";

    public string Name => ConsumerName;

    public bool Accepts(string eventType) => eventType == WorkflowEvents.AutomationHandler;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var p = message.Payload;
        var (code, documentType) = (p.GetProperty("code").GetString(), p.GetProperty("document_type").GetString());
        var handler = handlers.FirstOrDefault(h => h.Code == code && h.DocumentType == documentType)
            ?? throw new InvalidOperationException($"No installed module offers the workflow action {code} of {documentType}.");
        await handler.RunAsync(new WorkflowActionRequest(p.GetProperty("instance_id").GetGuid(), documentType!, p.GetProperty("document_id").GetGuid(),
            p.GetProperty("company_id").GetGuid(), p.GetProperty("action").GetString()!), transaction, cancellationToken).ConfigureAwait(false);
    }
}
