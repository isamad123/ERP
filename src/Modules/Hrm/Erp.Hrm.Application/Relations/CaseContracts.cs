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
    long? RowVersion);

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

/// <summary>The filters of the case list (the caller's own cases as a member, or every case of the audited companies).</summary>
public sealed record CaseQuery(Guid? CompanyId, string? Status, bool? AsAuditor, int? Limit, int? Offset);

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
}

/// <summary>
/// Cases (slice S1.72a Build items 1 to 6; FR-HRM-ERL-01 to -03, BR-14, FR-XM-05, -28 to -32). Every read and write checks membership (or the designated auditor
/// permission) in the service; anybody else gets "not found", so the existence of a case is never revealed. Every read of case content is access-logged with the
/// case and the purpose.
/// </summary>
public interface ICaseService
{
    Task<PeopleResult> OpenAsync(CaseOpen open, CancellationToken cancellationToken);

    Task<PeopleResult> RaiseAsync(CaseRaise raise, CancellationToken cancellationToken);

    /// <summary>The cases the caller raised: number, type, status and stage only (never notes, members or the decision's reasons).</summary>
    Task<PeopleResult> RaisedAsync(CancellationToken cancellationToken);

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
}
