namespace Erp.Kernel.Application.Workflow;

/// <summary>
/// The document types whose requests are confidential (<c>"confidential": true</c> in a module's <c>workflow.json</c>, S1.72a, R-1209). The engine's own answers know it from the manifest; the plain lists,
/// records and exports of the engine's tables and the change log ask this list and hold nothing of such a request. A test compares it with every manifest, so a new confidential type is added here.
/// </summary>
public static class ConfidentialRequests
{
    public static IReadOnlyList<string> Types { get; } = ["hrm.case_decision"];

    /// <summary>
    /// The types whose request is not for the people it is about while they did not make it themselves (<c>"tell_subjects": false</c>, R-1751): the page of the request answers them nothing, and neither do the
    /// plain lists, records, histories and exports of the engine's tables or the change log, whatever role they hold (X3, R-3352). The same test compares it with every manifest.
    /// </summary>
    public static IReadOnlyList<string> UntoldTypes { get; } = ["hrm.probation_review", "hrm.separation"];
}
