namespace Erp.Hrm.Contracts.Separations;

/// <summary>
/// Permissions of separations and the probation outcome (slice S1.25b, CR-081 S1.25b detail; FR-HRM-ONB-03, -06, -12, -13, -14). The generated writes of <c>hrm.separations</c> are closed; the
/// separation services write them. An employee reads and withdraws only their own; what HR and managers see is the data scope of their grant on <c>hrm.separations</c>.
/// </summary>
public static class SeparationPermissions
{
    public const string Read = "hrm.separations.read";

    /// <summary>The employee submits their own resignation and sees its status (every employee).</summary>
    public const string Submit = "hrm.separations.submit";

    /// <summary>HR records a resignation for someone, or another exit (termination, end of contract, retirement, death, absconding, other).</summary>
    public const string Record = "hrm.separations.record";

    /// <summary>Ask to withdraw an accepted separation before its last working day; a second person approves (Q10). Sensitive.</summary>
    public const string Reverse = "hrm.separations.reverse";

    /// <summary>The second person who approves the withdrawal of an accepted separation. Sensitive.</summary>
    public const string ReverseApprove = "hrm.separations.reverse_approve";

    /// <summary>Record the exit reason, rehire eligibility and note, and waive a notice shortfall (HR).</summary>
    public const string ExitData = "hrm.separations.exit_data";

    public const string ProbationRead = "hrm.probation_records.read";

    /// <summary>The line manager (or HR) proposes confirm, extend or not confirm for a probation.</summary>
    public const string ProbationPropose = "hrm.probation_records.propose";

    /// <summary>Every code declared in permissions.json for separations (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read, Submit, Record, Reverse, ReverseApprove, ExitData, ProbationPropose];
}

/// <summary>Document types, held kinds, events and job codes of separations (slice S1.25b).</summary>
public static class SeparationEvents
{
    public const string DocumentType = "hrm.separation";
    public const string ProbationDocumentType = "hrm.probation_review";
    public const string ReverseHeldKind = "hrm.separation.reverse";
    public const string AggregateType = "hrm.separation";

    /// <summary>The system option list of exit reasons (FR-HRM-ONB-13); a country pack or the customer adds to it.</summary>
    public const string ExitReasonList = "hrm.exit_reasons";

    /// <summary>The system option list of letter types (S1.24b): the letters proposed for an exit are items of it.</summary>
    public const string LetterTypeList = "hrm.letter_types";

    /// <summary>A separation was submitted or recorded and waits for acceptance (for HR).</summary>
    public const string Submitted = "hrm.separation.submitted";

    /// <summary>A separation was accepted: the employment is on notice (for the employee and HR).</summary>
    public const string Accepted = "hrm.separation.accepted";

    /// <summary>A separation was rejected or withdrawn (for the employee and HR).</summary>
    public const string Closed = "hrm.separation.closed";

    /// <summary>The leaver still holds open approval tasks that HR must hand over (for HR).</summary>
    public const string HandoverNeeded = "hrm.separation.handover_needed";

    /// <summary>The last working day is over: the employment is separated (for HR). The kernel-level fact is <c>hrm.employee_separated</c>.</summary>
    public const string Completed = "hrm.separation.completed";

    /// <summary>The probation outcome was proposed, for HR's sign-off.</summary>
    public const string ProbationProposed = "hrm.probation.proposed";

    /// <summary>HR signed off an extension: the employee, and nobody else, is told the new last day (R-1751). A confirmation reaches them by letter; "not confirmed" raises nothing.</summary>
    public const string ProbationExtended = "hrm.probation.extended";

    public const string CompletionJob = "hrm.separation_complete";
}

/// <summary>Statuses and kinds (the data design lists them).</summary>
public static class SeparationStatuses
{
    public const string Submitted = "submitted";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
    public const string Completed = "completed";

    public const string Resignation = "resignation";
    public const string Termination = "termination";

    /// <summary>Kinds HR records (the employee submits only a resignation).</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Resignation, Termination, "end_of_contract", "retirement", "death", "absconding", "other"];

    /// <summary>The probation outcomes.</summary>
    public static IReadOnlyList<string> Outcomes { get; } = ["confirm", "extend", "not_confirm"];
}

/// <summary>Error titles of separations (localization keys, <c>Separations/Localization/separations.*.json</c>).</summary>
public static class SeparationErrors
{
    /// <summary>The limited sign-in of the person who left is over already, or there never was one (G24).</summary>
    public const string SignInNotOpen = "errors.hrm.separations.sign_in_not_open";
    public const string KindInvalid = "errors.hrm.separations.kind_invalid";
    public const string EmploymentRequired = "errors.hrm.separations.employment_required";
    public const string NotYourEmployment = "errors.hrm.separations.not_your_employment";
    public const string EmploymentClosed = "errors.hrm.separations.employment_closed";
    public const string AlreadyOpen = "errors.hrm.separations.already_open";

    /// <summary>The person's own resignation cannot be taken now for a reason only HR may tell them (an exit HR recorded still waits for a decision; R-1748).</summary>
    public const string ContactHr = "errors.hrm.separations.contact_hr";
    public const string NoNoticePolicy = "errors.hrm.separations.no_notice_policy";
    public const string RequestedDayInvalid = "errors.hrm.separations.requested_day_invalid";
    public const string LastDayRequired = "errors.hrm.separations.last_day_required";
    public const string LastDayBeforeToday = "errors.hrm.separations.last_day_before_today";
    public const string NoteTooLong = "errors.hrm.separations.note_too_long";
    public const string ReasonUnknown = "errors.hrm.separations.reason_unknown";
    public const string WrongStatus = "errors.hrm.separations.wrong_status";
    public const string ReasonRequired = "errors.hrm.separations.reason_required";
    public const string NotWaiting = "errors.hrm.separations.not_waiting";
    public const string NotAccepted = "errors.hrm.separations.not_accepted";
    public const string ReverseHeld = "errors.hrm.separations.reverse_held";
    public const string ReversePending = "errors.hrm.separations.reverse_pending";
    public const string LastDayPassed = "errors.hrm.separations.last_day_passed";
    public const string NotYours = "errors.hrm.separations.not_yours";
    public const string OwnSeparation = "errors.hrm.separations.own_separation";
    public const string ShortfallNone = "errors.hrm.separations.shortfall_none";
    public const string LetterUnknown = "errors.hrm.separations.letter_unknown";
    public const string ProbationNone = "errors.hrm.separations.probation_none";
    public const string ProbationWaiting = "errors.hrm.separations.probation_waiting";
    public const string OutcomeInvalid = "errors.hrm.separations.outcome_invalid";
    public const string ExtensionDate = "errors.hrm.separations.extension_date";
    public const string ExtensionTooLong = "errors.hrm.separations.extension_too_long";
    public const string CommentsRequired = "errors.hrm.separations.comments_required";
    public const string ProbationNotWaiting = "errors.hrm.separations.probation_not_waiting";
    public const string ProbationOutOfDate = "errors.hrm.separations.probation_out_of_date";
    public const string ReviewFormFirst = "errors.hrm.separations.review_form_first";
    public const string ReviewFormIncomplete = "errors.hrm.separations.review_form_incomplete";
    public const string ReviewFormOther = "errors.hrm.separations.review_form_other";
    public const string ReviewFormNone = "errors.hrm.separations.review_form_none";
    public const string ReviewFormMissing = "errors.hrm.separations.review_form_missing";
    public const string ReviewFormHrOpen = "errors.hrm.separations.review_form_hr_open";
    public const string ReviewFormDecides = "errors.hrm.separations.review_form_decides";
    public const string ReviewFormChanged = "errors.hrm.separations.review_form_changed";
    public const string ProposalOpen = "errors.hrm.separations.proposal_open";
}

/// <summary>An employee submits a resignation (<paramref name="EmploymentId"/> empty: their own), or HR records an exit (<paramref name="Kind"/> other than resignation). The last working day asked for may be earlier than the notice allows (the shortfall is recorded, ruling Q6).</summary>
public sealed record SeparationRequest(Guid? EmploymentId, string? Kind, DateOnly? SubmittedOn, DateOnly? RequestedLastDay, DateOnly? LastWorkingDay, string? ExitReasonCode, string? Note);

/// <summary>A decision on a separation: a reason or note and the version the caller saw.</summary>
public sealed record SeparationDecision(string? Reason, long? RowVersion);

/// <summary>HR's exit data: the exit reason from the option list, rehire eligibility and note; a reason waives the notice shortfall (ruling Q6).</summary>
public sealed record ExitDataWrite(string? ExitReasonCode, bool? IsRehireEligible, string? RehireNote, string? WaiveShortfallReason, long? RowVersion);

/// <summary>One separation as the employee, the manager or HR sees it. The rehire fields are filled only for callers who may see them (HR).</summary>
public sealed record SeparationView(
    Guid Id, Guid CompanyId, Guid EmploymentId, string EmployeeNo, string? EmployeeName, string Kind, string Status, DateOnly SubmittedOn, int NoticePeriodDays, DateOnly? RequestedLastDay,
    DateOnly? LastWorkingDay, int? NoticeShortfallDays, string? ShortfallWaivedReason, string? ExitReasonCode, bool? IsRehireEligible, string? RehireNote, string? ReasonNote, Guid? WorkflowInstanceId,
    DateTimeOffset? AcceptedAt, DateTimeOffset? CompletedAt, bool Mine, bool ReversePending, long RowVersion);

public sealed record SeparationPage(IReadOnlyList<SeparationView> Items, int Total);

/// <summary>A separation with what HR works from: the checklist, the open items and the letters proposed for its kind.</summary>
public sealed record SeparationDetail(SeparationView Separation, SeparationOpenItems? OpenItems, IReadOnlyList<ProposedLetter> Letters)
{
    /// <summary>The limited sign-in the person got when they left (gap part G24, R-3863); null when the company gave none. HR only.</summary>
    public LeaverSignIn? LeaverSignIn { get; init; }
}

/// <summary>Until which day a leaver may sign in for their settlement, payslips and tax certificates, whether they still can, and whether the reader may end it.</summary>
public sealed record LeaverSignIn(DateOnly? Until, bool Open, bool MayEnd);

/// <summary>A letter type proposed for a separation (the draft is made by the letter service when HR asks).</summary>
public sealed record ProposedLetter(string LetterType, IReadOnlyDictionary<string, string> Label, Guid? DraftLetterId);

/// <summary>The probation of an employment with the manager's proposal and what it waits for.</summary>
public sealed record ProbationView(
    Guid Id, Guid CompanyId, Guid EmploymentId, string EmployeeNo, string? EmployeeName, DateOnly StartDate, DateOnly EndDate, DateOnly? ExtendedTo, DateOnly Due, string Status, DateOnly? DecisionDate,
    string? ProposedOutcome, DateOnly? ProposedExtensionTo, string? ProposalComments, DateTimeOffset? ProposedAt, Guid? WorkflowInstanceId, bool Waiting, long RowVersion, bool SentBack = false, ProbationFormView? ReviewForm = null);

/// <summary>How far the form of a probation review is (G30).</summary>
public static class ProbationFormStatuses
{
    public const string NotStarted = "not_started";
    public const string Draft = "draft";
    public const string Sent = "sent";
    public const string SignedOff = "signed";
}

/// <summary>
/// The form of a probation review (G30, FR-HRM-ONB-12). <paramref name="Status"/>: <c>not_started</c>, <c>draft</c>, <c>sent</c> (with the proposal that waits) or <c>signed</c>.
/// <paramref name="Required"/>: the probation policy names a form today. <paramref name="Complete"/>: every required question of the manager has an answer; <paramref name="HrOpen"/>: one of HR's
/// own has none yet, so the proposal cannot be approved. <paramref name="Mine"/>: the caller writes the manager's part and signs it with the proposal, which then names <paramref name="RowVersion"/>
/// (R-3703). No answer and no mark is in here.
/// </summary>
public sealed record ProbationFormView(bool Required, IReadOnlyDictionary<string, string> Name, Guid? ResponseId, string Status, bool Complete, bool HrOpen, DateTimeOffset? SentAt, bool Mine, long? RowVersion);

public sealed record ProbationPage(IReadOnlyList<ProbationView> Items, int Total);

/// <summary>
/// The manager's (or HR's) proposal at the probation's end: confirm, extend to a new last day, or not confirm, with comments. <paramref name="FormRowVersion"/>: the version of the review form that is
/// signed with it, required where the policy names a form (R-3703).
/// </summary>
public sealed record ProbationProposal(string? Outcome, DateOnly? ExtendTo, string? Comments, long? RowVersion, long? FormRowVersion = null);

/// <summary>The query of the separation list.</summary>
public sealed record SeparationQuery(string? Status, string? Kind, Guid? EmploymentId, bool Mine, bool Alumni, string? Search, int Page, int PageSize);

/// <summary>The query of the probation list.</summary>
public sealed record ProbationQuery(string? Status, bool Waiting, int Page, int PageSize);

/// <summary>
/// One thing still open for a person who is leaving (FR-XM-29). <paramref name="Source"/> names who owns it (<c>clearance</c>, <c>approval</c> or the code of a module that registered an
/// <see cref="ISeparationOpenItemSource"/>), <paramref name="Key"/> identifies it inside the source, <paramref name="TitleKey"/> is the localization key of its text and <paramref name="Title"/>
/// the customer's own words where it has them (a checklist item's title in each language). <paramref name="Detail"/> is a short code or number the text shows (a document type, a loan or claim
/// number). An item carries no amount (amounts are salary-class data; the owning module shows them to those who may see them). <paramref name="Link"/> is the screen where it is dealt with;
/// <paramref name="Blocking"/> says a final settlement waits for it.
/// </summary>
public sealed record SeparationOpenItem(string Source, string Key, string TitleKey, IReadOnlyDictionary<string, string>? Title, string? Detail, string? Link, bool Blocking, DateOnly? DueDate = null);

/// <summary>
/// What is still open for one employment (the answer of <see cref="ISeparationClearance"/>). <see cref="Complete"/> is true when nothing blocking is left: every clearance item is closed, the person
/// has no open approval tasks or requests, and every registered source reports nothing. S1.43 refuses a final settlement while it is false (FR-XM-29); this answer is data, never a block.
/// </summary>
public sealed record SeparationOpenItems(Guid EmploymentId, Guid? SeparationId, DateOnly? LastWorkingDay, IReadOnlyList<SeparationOpenItem> Items, bool Complete);

/// <summary>
/// The clearance contract of a leaver (slice S1.25b Build item 9; FR-HRM-ONB-04, FR-XM-29): the incomplete clearance items of the offboarding checklist (<c>hrm.checklist_items</c> where
/// <c>is_clearance</c> and <c>status = 'pending'</c>), the open approval tasks and requests of the person (kernel <c>IWorkflowQueries.OpenApprovalsOfAsync</c>) and the items of every
/// registered <see cref="ISeparationOpenItemSource"/>. An in-process answer to a module's own code: it takes no permission, so a caller shows it only to people who may see it. A
/// separation that does not exist yet gives an answer without a separation id (the open approvals of the person still count).
/// </summary>
public interface ISeparationClearance
{
    Task<SeparationOpenItems> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken);
}

/// <summary>
/// A module's own open items for a leaver, registered with the HR module (FR-XM-29): loans (S1.41), claims (S1.42), assets (later). Each module adds itself; the clearance contract asks
/// every registered source. A source answers for the employments asked, never for more.
/// </summary>
public interface ISeparationOpenItemSource
{
    /// <summary>The code of the module or area that owns the items (<c>loans</c>, <c>expenses</c>, <c>assets</c>).</summary>
    string Code { get; }

    Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken);
}

/// <summary>The payload of the held withdrawal of an accepted separation.</summary>
public sealed record SeparationReverseHeld(Guid SeparationId, long RowVersion);
