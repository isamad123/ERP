using System.Text.Json;

namespace Erp.Hrm.Contracts.Forms;

/// <summary>Permissions of the form designer and of responses (slice S1.48, CR-103 detail a: the codes are table plus action, as the data scope engine requires, so CR-103's "hrm.forms.design" and "hrm.forms.respond" are these). The generated writes of the three form tables are closed.</summary>
public static class FormPermissions
{
    /// <summary>Make and change forms and their draft versions, publish a version, retire a form (FR-HRM-PRF-03). Whoever holds it answers as the HR role.</summary>
    public const string Design = "hrm.form_definitions.design";

    /// <summary>Start, answer, save, submit and read responses: one's own and, by data scope, those of the people one is asked to review.</summary>
    public const string Respond = "hrm.form_responses.respond";

    /// <summary>The hand-written codes, kept in step with <c>Access/permissions.json</c> (a unit test compares them).</summary>
    public static readonly IReadOnlyList<string> HandWritten = [Design, Respond];
}

/// <summary>Names the form engine uses in events, the workflow and the response contexts.</summary>
public static class FormValues
{
    /// <summary>Document type of the sign-off of a submitted response (default route: the line manager of the person the response is about, given in the field line_manager, R-305; HR when there is none).</summary>
    public const string ResponseDocumentType = "hrm.form_response";

    public const string ContextReview = "review";
    public const string ContextProbation = "probation";

    /// <summary>The response of an onboarding item that asks for a form or a survey (slice S1.73b, ONB-02, ONB-10): the context id is the checklist item.</summary>
    public const string ContextOnboarding = "onboarding";

    /// <summary>
    /// The exit form of a leaver (slice S1.71c, FR-HRM-ONB-05, ONB-16): the context id is an item of the offboarding checklist. It has no sign-off route; once sent, the leaver sees only that
    /// it was sent and the answers are read only by holders of <c>hrm.separations.exit_data</c> in whose scope the leaver is.
    /// </summary>
    public const string ContextExit = "exit";
}

/// <summary>Starts a response. Either <see cref="FormVersionId"/> or <see cref="FormId"/> (its published version) names the form; <see cref="RespondentEmploymentId"/> defaults to the caller's own employment.</summary>
public sealed record FormResponseStartRequest(
    Guid? FormVersionId,
    Guid? FormId,
    Guid SubjectEmploymentId,
    Guid? RespondentEmploymentId,
    string ContextType,
    Guid ContextId);

/// <summary>The answer of the contract calls: success with the response, or the message key (and block ids) of the refusal.</summary>
public sealed record FormResponseResult(bool Succeeded, Guid? ResponseId, string? Error, IReadOnlyList<string> Fields)
{
    public static FormResponseResult Ok(Guid id) => new(true, id, null, []);

    public static FormResponseResult Refused(string error, IReadOnlyList<string>? fields = null) => new(false, null, error, fields ?? []);
}

/// <summary>
/// What a caller may read of a response: its state, the weighted score (only for a caller who may see the personal field class, GHR-02) and the answers of the sections the caller's role may see.
/// </summary>
public sealed record FormResponseSummary(
    Guid Id,
    Guid FormVersionId,
    Guid SubjectEmploymentId,
    Guid? RespondentEmploymentId,
    string ContextType,
    Guid ContextId,
    string Status,
    decimal? Score,
    DateTimeOffset? SubmittedAt,
    JsonElement Answers);

/// <summary>
/// The form response contract (slice S1.48, CR-103; R-020): the onboarding probation review (S1.25) and the appraisals (S1.49) start, submit and read responses through it and never touch the
/// form tables. Names are stable. In process only; the caller's identity and data scope decide, as for every endpoint.
/// </summary>
public interface IFormResponseService
{
    /// <summary>Starts a draft response of the form's published version for a subject, in the given context (one response per respondent and context).</summary>
    Task<FormResponseResult> StartAsync(FormResponseStartRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Submits a draft (mandatory and range checks, the score is worked out). With <paramref name="startSignOff"/> the sign-off of the line manager starts (document type
    /// <see cref="FormValues.ResponseDocumentType"/>); without it the caller closes the response itself with <see cref="LockAsync"/> when its own decision is made.
    /// </summary>
    Task<FormResponseResult> SubmitAsync(Guid responseId, bool startSignOff, CancellationToken cancellationToken);

    /// <summary>Signs off a submitted response that was not given to the workflow: it is locked and never changes again.</summary>
    Task<FormResponseResult> LockAsync(Guid responseId, CancellationToken cancellationToken);

    /// <summary>Reads a response as the caller's role sees it, or null when it does not exist or is out of the caller's scope.</summary>
    Task<FormResponseSummary?> ReadSummaryAsync(Guid responseId, CancellationToken cancellationToken);
}
