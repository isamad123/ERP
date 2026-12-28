namespace Erp.Kernel.Application.Workflow;

/// <summary>
/// The document types whose requests are confidential (<c>"confidential": true</c> in a module's <c>workflow.json</c>, S1.72a, R-1209). The engine's own answers know it from the manifest; the plain lists,
/// records and exports of the engine's tables and the change log ask this list and hold nothing of such a request. A test compares it with every manifest, so a new confidential type is added here.
/// </summary>
public static class ConfidentialRequests
{
    public static IReadOnlyList<string> Types { get; } = ["hrm.case_decision"];
}
