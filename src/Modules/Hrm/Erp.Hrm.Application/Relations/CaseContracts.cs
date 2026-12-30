using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Relations;

/// <summary>A new case type or a new version of one (Build item 1). Stages, outcomes and routing are checked by <see cref="CaseTypeConfig"/>.</summary>
public sealed record CaseTypeWrite(
    Guid? CompanyId,
    string? Code,
    JsonElement? Name,
    string? Kind,
    string? Confidentiality,
    JsonElement? Stages,
    JsonElement? Outcomes,
    JsonElement? Routing,
    bool? EmployeeMayRaise,
    long? RowVersion,
    JsonElement? Templates = null,
    bool? AnonymousAllowed = null,
    string? Reason = null);

/// <summary>Retires a case type version (a case already opened keeps it).</summary>
public sealed record CaseTypeRetire(long? RowVersion);

/// <summary>A case HR opens (Build item 1): the type, the parties (optional), what it is about and, optionally, who runs it (default the caller).</summary>
public sealed record CaseOpen(
    Guid? CompanyId,
    Guid? TypeId,
    Guid? ComplainantEmploymentId,
    Guid? RespondentEmploymentId,
    string? Summary,
    Guid? OwnerUserId,
    bool? DeclareNoConflict);

/// <summary>A grievance or complaint an employee raises about their own matter (Build item 1; the raiser is the complainant).</summary>
public sealed record CaseRaise(Guid? TypeId, Guid? EmploymentId, Guid? RespondentEmploymentId, string? Summary);

/// <summary>A note or an addendum (Build item 3): the text is sealed, the files are clean files of the case and are put on legal hold.</summary>
public sealed record CaseNoteWrite(string? Kind, string? Text, Guid? CorrectsNoteId, IReadOnlyList<Guid>? FileIds);

/// <summary>A new member of a case's team (Build item 1).</summary>
public sealed record CaseMemberWrite(Guid? UserId, string? Role);

/// <summary>The caller's answer to their own pending membership: no conflict (access opens) or a conflict (the membership ends with the reason).</summary>
public sealed record CaseDeclaration(bool? NoConflict, string? Reason);

/// <summary>A reason for removing a member, withdrawing or closing a case.</summary>
public sealed record CaseReason(string? Reason, long? RowVersion);

/// <summary>A stage move (Build item 4): to the named stage, or the next one when none is named; a reason is required unless it is the next one.</summary>
public sealed record CaseStageMove(string? To, string? Reason, long? RowVersion);

/// <summary>The owner's proposal of a decision (Build item 5): the outcome, the reasons (sealed as a proposal note) and the designated decider(s).</summary>
public sealed record CaseDecisionProposal(string? Outcome, string? Reasons, Guid? DeciderUserId, Guid? SecondDeciderUserId, long? RowVersion);

/// <summary>
/// The filters of the case list: the caller's own cases as a member, every case of the audited companies (<see cref="AsAuditor"/>), or (S1.72b, review S1.72 L5) the
/// standard cases whose type lets the complainant's line manager see them, where the caller is that manager today (<see cref="AsLineManager"/>).
/// </summary>
public sealed record CaseQuery(Guid? CompanyId, string? Status, bool? AsAuditor, int? Limit, int? Offset, bool? AsLineManager = null);

/// <summary>
/// A disciplinary step recorded on a case (slice S1.72b Build item 8; FR-HRM-ERL-02): a <c>notice</c> (show-cause notice, hearing notice; owners only) addressed
/// <c>to</c> the respondent or complainant, a <c>reply</c> received <c>from</c> one of them, or a <c>hearing</c> record with when and where it was held. The text is
/// sealed in the case's chain; files are clean files of the case (put on legal hold); a template named for the notice is made into a document at once.
/// </summary>
public sealed record CaseRecordWrite(string? Kind, string? Text, string? To, string? From, DateTimeOffset? HeldAt, string? Place, IReadOnlyList<Guid>? FileIds, string? Template, string? Language);

/// <summary>A document made from one of the case type's templates for a notice, hearing record, decision or appeal of the case (S1.72b Build item 8).</summary>
public sealed record CaseDocumentWrite(string? Template, string? Language);

/// <summary>The appeal against a decided case (S1.72b Build item 8): the grounds, files of the case, and the row version.</summary>
public sealed record CaseAppeal(string? Text, IReadOnlyList<Guid>? FileIds, long? RowVersion);

/// <summary>What the owner did with a proposed disciplinary action (S1.72b, finding 6): <c>started</c> in an existing flow (its kind and record), or <c>dismissed</c>.</summary>
public sealed record CaseActionResolve(string? Status, string? Kind, Guid? Ref, string? Note);

/// <summary>Sets or releases the case's legal hold (S1.72b Build item 12); a reason either way; a designated auditor gives a purpose.</summary>
public sealed record CaseLegalHold(bool? Hold, string? Reason, string? Purpose);

/// <summary>A message from the case team to the anonymous reporter of the case (S1.72b Build item 10), read with the reporter's code.</summary>
public sealed record CaseReporterMessage(string? Text);

/// <summary>A request to export the case's record (S1.72b Build item 12): the case-specific reason; a designated auditor gives a purpose.</summary>
public sealed record CaseExportRequest(string? Reason, string? Purpose);

/// <summary>The decision of another owner or designated auditor on a held case export.</summary>
public sealed record CaseExportDecision(bool? Approve, string? Note, string? Purpose);

/// <summary>Case types (slice S1.72a Build item 1; FR-HRM-ERL-01, -02).</summary>
public interface ICaseTypeService
{
    Task<PeopleResult> ListAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(CaseTypeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> NewVersionAsync(Guid id, CaseTypeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireAsync(Guid id, CaseTypeRetire retire, CancellationToken cancellationToken);

    /// <summary>The types an employee may raise in their company: code, names and kind only (never routing or intake).</summary>
    Task<PeopleResult> RaisableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The active types of a company for a person who may open cases there (<c>hrm.cases.create</c>; S1.72e, R-1682): code, names, kind and confidentiality only, never
    /// the routing. Setting types up stays <c>hrm.case_types.manage</c>.
    /// </summary>
    Task<PeopleResult> OpenableAsync(Guid? companyId, CancellationToken cancellationToken);
}

/// <summary>
/// Cases (slice S1.72a Build items 1 to 6; FR-HRM-ERL-01 to -03, BR-14, FR-XM-05, -28 to -32). Every read and write checks membership (or the designated auditor
/// permission) in the service; anybody else gets "not found", so the existence of a case is never revealed. Every read of case content is access-logged with the
/// case and the purpose.
/// </summary>
public interface ICaseService
{
    /// <summary>
    /// Finds people to name in a case (G1, R-3268): the employee number and the name of employees of a company, for whoever may open cases or set up their kinds there, or runs a
    /// case there as its owner. With <paramref name="team"/> only people who can sit on a team (a current employment and a sign-in). At least two characters, at most fifteen rows,
    /// written to the access log; nothing else of the person's record.
    /// </summary>
    Task<PeopleResult> PeopleAsync(Guid? companyId, string? search, bool team, CancellationToken cancellationToken);

    Task<PeopleResult> OpenAsync(CaseOpen open, CancellationToken cancellationToken);

    Task<PeopleResult> RaiseAsync(CaseRaise raise, CancellationToken cancellationToken);

    /// <summary>The cases the caller raised: number, type, status and stage only (never notes, members or the decision's reasons).</summary>
    Task<PeopleResult> RaisedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The people of the company who look after such matters or work in HR, by name, so the person can say confidentially that the matter is about one of them (R-3480): the one named is a
    /// party and never takes it in. The list says nothing of why somebody is on it.
    /// </summary>
    Task<PeopleResult> HrPeopleAsync(Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>The caller's memberships waiting for a declaration: the case number, type, role and the parties, so a conflict can be recognised.</summary>
    Task<PeopleResult> InvitationsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> DeclareAsync(Guid caseId, CaseDeclaration declaration, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(CaseQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> NotesAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> AddNoteAsync(Guid id, CaseNoteWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> MembersAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> AddMemberAsync(Guid id, CaseMemberWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveMemberAsync(Guid id, Guid memberId, CaseReason reason, CancellationToken cancellationToken);

    Task<PeopleResult> StageLogAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> MoveStageAsync(Guid id, CaseStageMove move, CancellationToken cancellationToken);

    Task<PeopleResult> ProposeDecisionAsync(Guid id, CaseDecisionProposal proposal, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid id, CaseReason reason, CancellationToken cancellationToken);

    Task<PeopleResult> CloseAsync(Guid id, CaseReason reason, CancellationToken cancellationToken);

    /// <summary>Checks the case's note chain (<c>hrm.cases.verify_chain</c> action of the slice: the owner or a designated auditor).</summary>
    Task<PeopleResult> VerifyAsync(Guid id, CancellationToken cancellationToken);

    // ---- S1.72b (CR-166): disciplinary steps, appeal, proposed actions, legal hold, the anonymous reporter, exports

    Task<PeopleResult> AddRecordAsync(Guid id, CaseRecordWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> DocumentAsync(Guid id, Guid noteId, CaseDocumentWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> AppealAsync(Guid id, CaseAppeal appeal, CancellationToken cancellationToken);

    Task<PeopleResult> ActionsAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> ResolveActionAsync(Guid id, Guid actionId, CaseActionResolve resolve, CancellationToken cancellationToken);

    Task<PeopleResult> LegalHoldAsync(Guid id, CaseLegalHold hold, CancellationToken cancellationToken);

    Task<PeopleResult> ReporterMessageAsync(Guid id, CaseReporterMessage message, CancellationToken cancellationToken);

    Task<PeopleResult> RequestExportAsync(Guid id, CaseExportRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ExportsAsync(Guid id, string? purpose, CancellationToken cancellationToken);

    Task<PeopleResult> DecideExportAsync(Guid id, Guid exportId, CaseExportDecision decision, CancellationToken cancellationToken);
}

/// <summary>
/// Who calls the public anonymous-report API: the language they read and their address, which only the in-memory call limit of the serving host uses (as a hash, for
/// one minute) and which is never written to the database, a log or an event (S1.72b finding 5, R-1292).
/// </summary>
public sealed record AnonymousCaller(string? Address, string Language);

/// <summary>An anonymous report (S1.72b Build item 10): the type, what happened, the form token of the page and the honeypot field <c>website</c> (left empty by people).</summary>
public sealed record AnonymousReportSubmit(Guid? TypeId, string? Summary, string? FormToken, string? Website);

/// <summary>The reporter's code, to read the report's status and the team's messages.</summary>
public sealed record AnonymousReportCode(string? Code);

/// <summary>The reporter's answer to the team, with their code.</summary>
public sealed record AnonymousReportMessage(string? Code, string? Text, string? FormToken, string? Website);

/// <summary>
/// The public anonymous-report API of the customer's host (slice S1.72b Build item 10, finding 5; FR-HRM-ERL-03, BR-14): closed (the same 404 everywhere) until
/// <c>hrm.erl.anonymous_reporting_enabled</c> is on and the notice and both call limits are set. A report opens a case of a type that allows it, with no opener and no
/// identifier of any kind; the reporter gets a code shown once, which is the only way back to the report. No address, agent or account is stored.
/// </summary>
public interface IAnonymousReports
{
    Task<Recruitment.CareersResult> SiteAsync(AnonymousCaller caller, CancellationToken cancellationToken);

    Task<Recruitment.CareersResult> SubmitAsync(AnonymousCaller caller, AnonymousReportSubmit submit, CancellationToken cancellationToken);

    Task<Recruitment.CareersResult> StatusAsync(AnonymousCaller caller, AnonymousReportCode code, CancellationToken cancellationToken);

    Task<Recruitment.CareersResult> MessageAsync(AnonymousCaller caller, AnonymousReportMessage message, CancellationToken cancellationToken);
}
