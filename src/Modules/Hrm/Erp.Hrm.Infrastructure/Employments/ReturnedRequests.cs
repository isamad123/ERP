using Erp.Kernel.Contracts.Workflow;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The end of a request that had been sent back to its sender (S1.99, R-3123): its sender withdraws it, or an administrator cancels it. Nobody decides anything then, so it is never refused for the state
/// of the document: the draft the return made is ended with it, and a document that the return, or its owner, already ended stays as it is.
/// </summary>
internal static class ReturnedRequests
{
    /// <summary>Whether the handler goes on. <paramref name="waits"/>: the document waits for a decision; <paramref name="draft"/>: it is the draft of this very request.</summary>
    public static bool GoesOn(WorkflowOutcome outcome, bool waits, bool draft, string refusal) =>
        waits || (outcome.WasReturned ? draft : throw new WorkflowException(refusal));
}
