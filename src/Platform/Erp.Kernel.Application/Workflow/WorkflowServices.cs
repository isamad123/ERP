using System.Text.Json;

namespace Erp.Kernel.Application.Workflow;

/// <summary>One field a document type offers to conditions (labels in English and Urdu).</summary>
public sealed record WorkflowFieldView(string Name, string Type, IReadOnlyDictionary<string, string> Label, IReadOnlyList<string> Choices);

/// <summary>A registered, licensed document type (slice S1.10 build item 1).</summary>
public sealed record WorkflowDocumentTypeView(
    string Code,
    string Module,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyList<WorkflowFieldView> Fields,
    bool BulkApproval,
    bool RequiresApproval,
    string? DecidePermission,
    bool Confidential = false);

/// <summary>A problem of a route: where and what (a localization key).</summary>
public sealed record RouteProblemView(string Path, string Error);

/// <summary>
/// A route (definition) with its active version and its readiness: <see cref="Ready"/> is false and <see cref="Problems"/>
/// says why when the active version could not be activated today, or when no version is active (ADM-ONB-03 "approvers
/// defined", data for S1.18).
/// </summary>
public sealed record WorkflowDefinitionView(
    Guid Id,
    string Code,
    string DocumentType,
    IReadOnlyDictionary<string, string> Name,
    string Status,
    Guid? ActiveVersionId,
    int? ActiveVersion,
    bool RequiresApproval,
    long RowVersion,
    bool Ready,
    IReadOnlyList<RouteProblemView> Problems);

/// <summary>
/// One version of a route: draft (editable), active (frozen) or retired. <see cref="RunningInstances"/> counts the requests
/// still running or returned on this version; they finish on it (slice S1.15c, FR-KRN-WFL-10; set by the detail read only).
/// </summary>
public sealed record WorkflowVersionView(
    Guid Id,
    Guid DefinitionId,
    int Version,
    string Status,
    JsonElement Route,
    DateTimeOffset? ActivatedAt,
    Guid? ActivatedBy,
    long RowVersion,
    int RunningInstances = 0);

/// <summary>A route with its versions, and how long a step waits that sets no limit of its own (G26, B109).</summary>
public sealed record WorkflowDefinitionDetail(WorkflowDefinitionView Definition, IReadOnlyList<WorkflowVersionView> Versions, StandardTimeLimit StandardLimit);

/// <summary>The time limit in force where a step names none (setting <c>wf.escalation.default_working_days</c>): for the customer, and for each company with a limit of its own.</summary>
public sealed record StandardTimeLimit(int WorkingDays, IReadOnlyList<CompanyTimeLimit> Companies);

public sealed record CompanyTimeLimit(Guid CompanyId, int WorkingDays);

/// <summary>A new draft: a copy of <see cref="CopyOf"/> (a version of the same route), or <see cref="Route"/>, or a copy of the active version.</summary>
public sealed record NewDraftRequest(Guid? CopyOf, JsonElement? Route);

public sealed record EditDraftRequest(JsonElement? Route, long? RowVersion);

public sealed record RouteCheckView(bool Ready, IReadOnlyList<RouteProblemView> Problems);

public sealed record ActivateVersionRequest(long? RowVersion, string? Reason);

/// <summary><see cref="Outcome"/> is <c>done</c>, or <c>pending</c> when a second administrator must approve (maker-checker).</summary>
public sealed record ActivationResult(string Outcome, WorkflowVersionView? Version, Guid? RequestId);

public sealed record DeactivateDefinitionRequest(string? Reason, long? RowVersion);

/// <summary>A sample document for the simulator (FR-KRN-WFL-12): the company, the field values the conditions read, who asks and whom it is about.</summary>
public sealed record SimulationRequest(Guid CompanyId, Guid? RequesterUserId, IReadOnlyList<Guid>? SubjectUserIds, IReadOnlyDictionary<string, JsonElement>? Values);

/// <summary>A person the simulator names.</summary>
public sealed record SimulatedPerson(Guid UserId, string Name);

/// <summary>
/// One step of a simulated route. <see cref="Outcome"/> is <c>assigned</c>, <c>skipped</c> or <c>cannot_assign</c>; <see cref="Reason"/> says why
/// a step is skipped or stuck; <see cref="Via"/> is <c>approver</c>, <c>fallback</c> or <c>moved_up</c>; <see cref="Role"/> is the role of a queue step; <see cref="Mode"/> and <see cref="Quorum"/> say how many of the people must approve (FR-KRN-WFL-04).
/// </summary>
public sealed record SimulatedStep(
    string Key,
    IReadOnlyDictionary<string, string> Name,
    string Outcome,
    string? Reason,
    string? Via,
    string? Role,
    int? TimeLimitWorkingDays,
    IReadOnlyList<SimulatedPerson> People,
    string Mode = "any",
    int Quorum = 0);

/// <summary>The route as the engine would run it now, assuming every assigned step is approved. <see cref="Approvable"/> is false when no step gets a task or one has no approver.</summary>
public sealed record SimulationResult(bool Approvable, IReadOnlyList<SimulatedStep> Steps);

/// <summary>Runs a route version (draft or not) against a sample document and writes nothing (FR-KRN-WFL-12, R-1700).</summary>
public interface IWorkflowSimulator
{
    Task<SimulationResult> SimulateAsync(Guid versionId, SimulationRequest request, CancellationToken cancellationToken);
}

/// <summary>Route administration (slice S1.10 build item 2, rulings Q2, Q10).</summary>
public interface IWorkflowAdministration
{
    Task<IReadOnlyList<WorkflowDocumentTypeView>> DocumentTypesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowDefinitionView>> DefinitionsAsync(CancellationToken cancellationToken);

    Task<WorkflowDefinitionDetail?> DefinitionAsync(Guid id, CancellationToken cancellationToken);

    Task<WorkflowVersionView> NewDraftAsync(Guid definitionId, NewDraftRequest request, CancellationToken cancellationToken);

    Task<WorkflowVersionView> EditDraftAsync(Guid versionId, EditDraftRequest request, CancellationToken cancellationToken);

    Task<RouteCheckView> CheckAsync(Guid versionId, CancellationToken cancellationToken);

    /// <summary>What activating this version changes against the one in force (S1.74d2, FR-ADM-NAV-07).</summary>
    Task<Contracts.Audit.VersionChangeSummary> ChangesAsync(Guid versionId, CancellationToken cancellationToken);

    Task<ActivationResult> ActivateAsync(Guid versionId, ActivateVersionRequest request, CancellationToken cancellationToken);

    Task<WorkflowDefinitionView> DeactivateAsync(Guid definitionId, DeactivateDefinitionRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// A task in the caller's inbox (slice S1.10 rulings Q12, Q8): their own, a queue task of a role they hold that they may
/// claim (<see cref="Queue"/>), or a task of someone who delegated to them (<see cref="ActingForUserId"/>: "for Sara").
/// <see cref="BulkApproval"/> says whether the document type and the step allow bulk approval.
/// </summary>
public sealed record InboxItem(
    Guid TaskId,
    Guid InstanceId,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    IReadOnlyDictionary<string, string> Title,
    string Link,
    string StepKey,
    IReadOnlyDictionary<string, string> StepName,
    Guid RequesterUserId,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? DueAt,
    bool Queue,
    Guid? RoleId,
    bool WaitingForInformation,
    string Module,
    Guid? ActingForUserId,
    bool Overdue,
    int EscalationLevel,
    bool BulkApproval,
    string? RequesterName = null,
    string? ActingForName = null);

/// <summary>
/// Inbox filters (ruling Q12); all optional. <see cref="Sort"/> is <c>received</c> (default, oldest first) or <c>due</c>
/// (soonest first, tasks without a time limit last). <see cref="Limit"/> is 1 to 1000 (default 1000).
/// </summary>
public sealed record InboxQuery(
    string? Module = null,
    string? DocumentType = null,
    Guid? CompanyId = null,
    Guid? RequesterUserId = null,
    string? Step = null,
    bool? Waiting = null,
    bool? Overdue = null,
    DateTimeOffset? ReceivedFrom = null,
    DateTimeOffset? ReceivedTo = null,
    string? Sort = null,
    int? Limit = null);

/// <summary>Open tasks of one document type in the caller's inbox, and how many are past their time limit.</summary>
public sealed record InboxTypeCount(string DocumentType, string Module, IReadOnlyDictionary<string, string> Name, int Count, int Overdue);

/// <summary>
/// Counts for menus and badges (ruling Q12). <see cref="ChangeApprovals"/> is the number of pending maker-checker
/// requests of other people the caller may be asked to decide (S1.06; decided on their own endpoints).
/// </summary>
public sealed record InboxCounts(int Total, int Overdue, IReadOnlyList<InboxTypeCount> DocumentTypes, int ChangeApprovals)
{
    /// <summary>Whether the caller sees the list of changes waiting for a second person: the answer of that list's own check (S1.86, R-2419).</summary>
    public bool SeesChanges { get; init; }
}

/// <summary>
/// Approve several tasks at once (ruling Q12): each is checked and decided on its own. <see cref="ConfirmedCount"/> is the number the user was shown and confirmed
/// (slice S1.69a, FR-XM-32); it must equal the number of tasks sent.
/// </summary>
public sealed record BulkApproveRequest(IReadOnlyList<Guid>? TaskIds, string? Comment, int? ConfirmedCount = null);

/// <summary>The tasks to check before a bulk approval is confirmed (slice S1.69a): nothing is decided.</summary>
public sealed record BulkCheckRequest(IReadOnlyList<Guid>? TaskIds);

/// <summary>One task of a bulk check: <c>eligible</c>, or <c>refused</c> with the localization key of the reason.</summary>
public sealed record BulkCheckItem(Guid TaskId, string Outcome, string? Error);

/// <summary>The bulk check: which tasks a bulk approval would decide now and which it would refuse (slice S1.69a).</summary>
public sealed record BulkCheckResult(int Eligible, int Refused, IReadOnlyList<BulkCheckItem> Items);

/// <summary>Filters of the inbox summary (slice S1.69a): module, document type, company and age in whole days of a task already waiting.</summary>
public sealed record InboxSummaryQuery(string? Module = null, string? DocumentType = null, Guid? CompanyId = null, int? MinAgeDays = null, int? MaxAgeDays = null);

/// <summary>Tasks of one age bucket (<c>0_1</c>, <c>2_3</c>, <c>4_7</c>, <c>8_plus</c> whole days since the task arrived).</summary>
public sealed record InboxAgeBucket(string Bucket, int Count);

/// <summary>One document type in the summary: its open tasks, those past their time limit, the ones that came by escalation or delegation, and its age buckets.</summary>
public sealed record InboxSummaryType(
    string DocumentType, string Module, IReadOnlyDictionary<string, string> Name, int Count, int Overdue, int Escalated, int Delegated, bool BulkApproval, IReadOnlyList<InboxAgeBucket> Ages);

/// <summary>The workspace summary of the caller's inbox (slice S1.69a, FR-HRM-WSP-06): totals, by document type and by age; <see cref="BulkEnabled"/> is the tenant switch.</summary>
public sealed record InboxSummary(int Total, int Overdue, int Escalated, int Delegated, bool BulkEnabled, IReadOnlyList<InboxSummaryType> DocumentTypes, IReadOnlyList<InboxAgeBucket> Ages);

/// <summary>The result for one task: <c>approved</c>, or <c>refused</c> with the reason's localization key.</summary>
public sealed record TaskActionResult(Guid TaskId, string Outcome, string? Status, string? Error);

public sealed record BulkResult(int Done, int Refused, IReadOnlyList<TaskActionResult> Results);

/// <summary>A task now open on one of the caller's requests: who must decide it and by when.</summary>
public sealed record MyRequestTask(Guid TaskId, string StepKey, IReadOnlyDictionary<string, string> StepName, Guid? AssigneeUserId, Guid? AssigneeRoleId, DateTimeOffset? DueAt, bool Overdue);

/// <summary>A question an approver asked that waits for the requester's answer.</summary>
public sealed record WaitingQuestion(Guid TaskId, Guid? AskedBy, DateTimeOffset AskedAt, string? Question);

/// <summary>One of the caller's own requests ("my requests", ruling Q12).</summary>
public sealed record MyRequestView(
    Guid Id,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    IReadOnlyDictionary<string, string> Title,
    string Link,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<MyRequestTask> CurrentTasks,
    IReadOnlyList<WaitingQuestion> Questions);

/// <summary><see cref="Status"/>: running, returned, approved, rejected, cancelled (default: running and returned). <see cref="Limit"/> 1 to 200. <see cref="OpenQuestion"/>: only requests with a question
/// waiting for the requester, however old they are (S1.95, R-3008).</summary>
public sealed record MyRequestsQuery(string? Status = null, int? Limit = null, bool OpenQuestion = false);

public sealed record WorkflowTaskView(
    Guid Id,
    string StepKey,
    IReadOnlyDictionary<string, string> StepName,
    string Status,
    Guid? AssigneeUserId,
    Guid? AssigneeRoleId,
    Guid? ActingForUserId,
    Guid? ActedBy,
    DateTimeOffset? ActedAt,
    string? Comment,
    DateTimeOffset? DueAt,
    DateTimeOffset? InfoRequestedAt,
    Guid? InfoRequestedBy,
    DateTimeOffset? ClaimedAt,
    long RowVersion,
    int EscalationLevel,
    DateTimeOffset? EscalatedAt);

public sealed record WorkflowInstanceView(
    Guid Id,
    Guid VersionId,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    string Status,
    Guid? RequesterUserId,
    IReadOnlyList<Guid> SubjectUserIds,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    JsonElement Values,
    IReadOnlyDictionary<string, string> Title,
    string Link);

/// <summary>
/// One row of the decision history (append-only): event, who, for whom, when, and its details. S1.12d: the display names
/// of the actor and of the person acted for (null when not known), for the inbox screen.
/// </summary>
public sealed record WorkflowHistoryView(Guid Id, Guid? TaskId, string Event, Guid? ActorId, Guid? ActingForUserId, DateTimeOffset At, JsonElement Details,
    string? ActorName = null, string? ActingForName = null);

/// <summary>
/// A declared field of the document type (manifest <c>fields</c>) with its value in the request (slice S1.12d Build item 20).
/// <see cref="DisplayName"/> is the person's display name of a <c>user</c> field; <see cref="DisplayNames"/> the name of a
/// <c>company</c> or <c>org_unit</c> field in each language; both null for other types or when not found.
/// </summary>
public sealed record WorkflowFieldValue(string Name, string Type, IReadOnlyDictionary<string, string> Label, JsonElement? Value, string? DisplayName,
    IReadOnlyDictionary<string, string>? DisplayNames);

/// <summary>
/// What the inbox screen shows beside a task (slice S1.12d Build items 20 and 21; FR-XM-32): the document type, the
/// requester and the person acted for by name, the declared fields, and the actions the engine would accept from the caller
/// on this task now (<c>approve</c>, <c>reject</c>, <c>return</c>, <c>ask</c>, <c>reassign</c>, <c>claim</c>, <c>release</c>);
/// the server still checks every decision. <see cref="ReasonRequired"/> lists the actions that need a reason;
/// <see cref="LeftOut"/> the labels of the fields the request keeps from everybody because they would tell one person's pay (R-2690, R-2693): the document's own page has them.
/// <see cref="PhoneCheck"/> is set on a phone that has not passed the check of pay: the amounts it does not get although its owner may see them (S1.74d, R-2684).
/// </summary>
public sealed record WorkflowTaskContext(
    string Module,
    IReadOnlyDictionary<string, string> DocumentTypeName,
    string? RequesterName,
    string? ActingForName,
    bool Queue,
    bool BulkApproval,
    IReadOnlyList<WorkflowFieldValue> Fields,
    IReadOnlyList<string> Actions,
    IReadOnlyList<string> ReasonRequired,
    IReadOnlyList<IReadOnlyDictionary<string, string>> LeftOut,
    WorkflowPhoneCheck? PhoneCheck = null);

/// <summary>What a phone must pass before it gets the amounts named in <see cref="Fields"/> (their labels in each language): the function asked and the refusal it would get, as the pages of pay answer them.</summary>
public sealed record WorkflowPhoneCheck(string Function, string Error, IReadOnlyList<IReadOnlyDictionary<string, string>> Fields);

public sealed record WorkflowTaskDetail(WorkflowTaskView Task, WorkflowInstanceView Request, IReadOnlyList<WorkflowHistoryView> History, WorkflowTaskContext? Context = null);

/// <summary>A comment (approve) or reason (reject, return); reject and return need one.</summary>
public sealed record DecisionRequest(string? Comment);

public sealed record ReassignRequest(Guid? ToUserId, string? Reason);

public sealed record AskRequest(string? Question);

public sealed record AnswerRequest(string? Answer);

public sealed record WithdrawRequest(string? Reason);

/// <summary>The request after a decision: its status and the tasks now open.</summary>
public sealed record DecisionResult(Guid InstanceId, string Status, IReadOnlyList<Guid> OpenTaskIds);

/// <summary>The approver's and the requester's side of a request (slice S1.10 build item 5 and the inbox list, rulings Q7, Q12).</summary>
public interface IWorkflowInbox
{
    Task<IReadOnlyList<InboxItem>> InboxAsync(InboxQuery query, CancellationToken cancellationToken);

    Task<InboxCounts> CountsAsync(CancellationToken cancellationToken);

    /// <summary>The cross-module summary of the caller's inbox for the workspace (slice S1.69a): counts by document type and age, overdue, escalated and delegated.</summary>
    Task<InboxSummary> SummaryAsync(InboxSummaryQuery query, CancellationToken cancellationToken);

    /// <summary>Which of the tasks a bulk approval would decide now (nothing is decided or written; slice S1.69a).</summary>
    Task<BulkCheckResult> BulkCheckAsync(BulkCheckRequest request, CancellationToken cancellationToken);

    Task<WorkflowTaskDetail?> TaskAsync(Guid taskId, CancellationToken cancellationToken);

    Task<DecisionResult> ApproveAsync(Guid taskId, DecisionRequest request, CancellationToken cancellationToken);

    Task<DecisionResult> RejectAsync(Guid taskId, DecisionRequest request, CancellationToken cancellationToken);

    Task<DecisionResult> ReturnAsync(Guid taskId, DecisionRequest request, CancellationToken cancellationToken);

    Task<DecisionResult> ReassignAsync(Guid taskId, ReassignRequest request, CancellationToken cancellationToken);

    /// <summary>The people <see cref="ReassignAsync"/> would accept for the task now, by name (at most 30), for whoever may pass it on; "not found" for everybody else (G26, B110, R-3925).</summary>
    Task<IReadOnlyList<TaskPerson>> PeopleForAsync(Guid taskId, string? search, CancellationToken cancellationToken);

    Task<DecisionResult> AskAsync(Guid taskId, AskRequest request, CancellationToken cancellationToken);

    Task<DecisionResult> AnswerAsync(Guid instanceId, AnswerRequest request, CancellationToken cancellationToken);

    Task<DecisionResult> WithdrawAsync(Guid instanceId, WithdrawRequest request, CancellationToken cancellationToken);

    /// <summary>Takes a role-queue task (KRN-WFL-02 "queue with claim"): only one holder can have it.</summary>
    Task<DecisionResult> ClaimAsync(Guid taskId, CancellationToken cancellationToken);

    /// <summary>Gives a claimed queue task back to the role's queue (the claimer only, not while their question waits).</summary>
    Task<DecisionResult> ReleaseAsync(Guid taskId, CancellationToken cancellationToken);

    Task<BulkResult> BulkApproveAsync(BulkApproveRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<MyRequestView>> MyRequestsAsync(MyRequestsQuery query, CancellationToken cancellationToken);
}

// ====================================================================== administration (build item 9, ruling Q13)

/// <summary>
/// Monitor filters: <see cref="Status"/> (default running and returned), <see cref="Overdue"/> (a task past its time
/// limit), <see cref="CannotAssign"/> (a task nobody could be found for). <see cref="Limit"/> 1 to 500 (default 200);
/// <see cref="After"/> continues from the last id of the previous page (newest first).
/// </summary>
public sealed record MonitorQuery(
    string? DocumentType = null,
    string? Status = null,
    Guid? CompanyId = null,
    bool? Overdue = null,
    bool? CannotAssign = null,
    Guid? After = null,
    int? Limit = null);

/// <summary>Who a request waits for (S1.99): a person's name, or the role whose queue holds it; neither when nobody could be found. <paramref name="TaskId"/> is what is passed on (G26, B110).</summary>
public sealed record WaitingFor(string? Person, IReadOnlyDictionary<string, string>? Role, Guid? TaskId = null);

/// <summary>Somebody a task can be passed on to (G26, B110).</summary>
public sealed record TaskPerson(Guid Id, string DisplayName, string Username);

/// <summary>
/// A request as the monitor lists it. S1.99 (additive): the name of its type and of who sent it, whether it is confidential (then it names nobody), whether this person may cancel it now, and, for an administrator
/// of its company, who it waits for.
/// </summary>
public sealed record MonitorItem(
    Guid Id,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    string Status,
    Guid? RequesterUserId,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyDictionary<string, string> Title,
    string Link,
    int OpenTasks,
    bool Overdue,
    bool CannotAssign,
    IReadOnlyDictionary<string, string>? TypeName = null,
    string? RequesterName = null,
    bool Confidential = false,
    bool CanCancel = false,
    IReadOnlyList<WaitingFor>? WaitingFor = null,
    bool CanPassOn = false);

/// <summary>A request with all its tasks and its decision history.</summary>
public sealed record RequestDetail(WorkflowInstanceView Request, IReadOnlyList<WorkflowTaskView> Tasks, IReadOnlyList<WorkflowHistoryView> History);

public sealed record CancelRequest(string? Reason);

/// <summary>An open task of a user, for the administrator (ADM-USR-03).</summary>
public sealed record UserOpenTask(
    Guid TaskId,
    Guid InstanceId,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    IReadOnlyDictionary<string, string> Title,
    string StepKey,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? DueAt,
    bool Overdue);

public sealed record ReassignAllRequest(Guid? ToUserId, string? Reason);

/// <summary>Administration of requests (ADM-USR-03, FR-XM-29; slice S1.10 ruling Q13).</summary>
public interface IWorkflowMonitor
{
    Task<IReadOnlyList<MonitorItem>> RequestsAsync(MonitorQuery query, CancellationToken cancellationToken);

    Task<RequestDetail?> RequestAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<DecisionResult> CancelAsync(Guid instanceId, CancelRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<UserOpenTask>> OpenTasksOfAsync(Guid userId, CancellationToken cancellationToken);

    Task<BulkResult> ReassignOpenTasksAsync(Guid userId, ReassignAllRequest request, CancellationToken cancellationToken);
}

// ====================================================================== delegation (build item 6, ruling Q8)

/// <summary>
/// A delegation: <see cref="FromUserId"/> (administrators only; self-service delegates the caller's own approvals) hands
/// approvals to <see cref="ToUserId"/> from the first day to the last day (whole days in the customer's time zone),
/// for the document types and companies listed (empty or absent: all).
/// </summary>
public sealed record DelegationRequest(
    Guid? FromUserId,
    Guid? ToUserId,
    DateOnly? From,
    DateOnly? To,
    IReadOnlyList<string>? DocumentTypes,
    IReadOnlyList<Guid>? CompanyIds,
    string? Reason);

/// <summary>A delegation; <see cref="InForce"/> is true while it is active and today is within its days.</summary>
public sealed record DelegationView(
    Guid Id,
    Guid FromUserId,
    Guid ToUserId,
    DateOnly From,
    DateOnly To,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    IReadOnlyList<string> DocumentTypes,
    IReadOnlyList<Guid> CompanyIds,
    string? Reason,
    string Status,
    bool InForce,
    long RowVersion,
    // Gap part G2: the two people's names, on the caller's own delegations only, so the page need not read a list of users to name them.
    string? FromUserName = null,
    string? ToUserName = null);

/// <summary>The caller's delegations: given to others, and received from others.</summary>
public sealed record MyDelegations(IReadOnlyList<DelegationView> Given, IReadOnlyList<DelegationView> Received);

public sealed record RevokeDelegationRequest(string? Reason);

/// <summary>Delegation and out-of-office substitution (KRN-WFL-05, HRM-SSP-07, ADM-ROL-09; ruling Q8).</summary>
public interface IDelegationService
{
    Task<MyDelegations> MineAsync(CancellationToken cancellationToken);

    Task<DelegationView> CreateMineAsync(DelegationRequest request, CancellationToken cancellationToken);

    Task<DelegationView> RevokeMineAsync(Guid id, RevokeDelegationRequest request, CancellationToken cancellationToken);

    /// <summary>An administrator delegates on behalf of <see cref="DelegationRequest.FromUserId"/>.</summary>
    Task<DelegationView> CreateAsync(DelegationRequest request, CancellationToken cancellationToken);

    Task<DelegationView> RevokeAsync(Guid id, RevokeDelegationRequest request, CancellationToken cancellationToken);
}
