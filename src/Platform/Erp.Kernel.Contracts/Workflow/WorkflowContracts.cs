using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Workflow;

/// <summary>
/// What a module sends for approval (slice S1.10 ruling Q11): its document, the document's company, the people the
/// document is about (excluded from approving, like the requester, ruling Q6) and the values the route's conditions may
/// test, keyed by the field names the document type declares. The values are frozen in the request (ruling Q5).
/// </summary>
public sealed record WorkflowStartRequest(
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    IReadOnlyList<Guid> SubjectUserIds,
    IReadOnlyDictionary<string, JsonElement> Values)
{
    /// <summary>
    /// The names in <see cref="Values"/> that the route's conditions may test but that no page, history, file or message of the request shows (R-2690), because here the value would tell
    /// something about one person: the approver reads it on the document's own page, which has its own rules. A route decides exactly as it would with the value shown.
    /// </summary>
    public IReadOnlyCollection<string> RouteOnly { get; init; } = [];
}

/// <summary>The request the engine opened (or resumed): its id, status and the first open tasks.</summary>
public sealed record WorkflowStarted(Guid InstanceId, string Status, IReadOnlyList<Guid> OpenTaskIds)
{
    /// <summary>Everybody the first step names is the requester or a person the document is about (<see cref="CannotAssign"/>).</summary>
    public const string OnlyExcluded = "only_excluded";

    /// <summary>
    /// Why the first step has nobody who may decide it (its task waits for an administrator), or null when it was given to somebody (S1.82a, additive): a module that would rather refuse than let
    /// the request wait rolls its transaction back and says so.
    /// </summary>
    public string? CannotAssign { get; init; }
}

/// <summary>
/// The kernel workflow engine as modules use it (FR-KRN-WFL-01, FR-HRM-LVE-05; slice S1.10 ruling Q11). In-process only.
/// Both calls run inside the module's own open transaction, so the document and its request are saved together or not at
/// all. The requester is the signed-in user. Refusals are <see cref="WorkflowException"/> with a localization key.
/// </summary>
public interface IWorkflowService
{
    /// <summary>Opens a request on the document type's active route (refused when no route is active, ruling R3).</summary>
    Task<WorkflowStarted> StartAsync(WorkflowStartRequest request, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Sends a returned request back after the requester corrected the document (ruling Q7): the route starts again from
    /// the first step on the same version, with the new values; the history is kept. Requester and subjects stay. Only the
    /// requester (the signed-in user) may resubmit; anyone else is refused with <c>errors.workflow.not_requester</c>
    /// (review S1.10a finding 3, CR-059).
    /// </summary>
    /// <remarks>
    /// Lock order: a decision locks the request and then, through the outcome handler, the document. A module that locks
    /// its document before calling <see cref="StartAsync"/> or this method can meet a decision in the opposite order; the
    /// database then cancels one of the two (deadlock), the workflow endpoints answer 409 <c>errors.workflow.busy</c> and
    /// the module should answer the same (R-050). Money values are sent in the company's base currency (R-051).
    /// </remarks>
    Task<WorkflowStarted> ResubmitAsync(string documentType, Guid documentId, IReadOnlyDictionary<string, JsonElement> values, DbTransaction transaction, CancellationToken cancellationToken) =>
        ResubmitAsync(documentType, documentId, values, [], transaction, cancellationToken);

    /// <summary>As above, with the values only the route may test (<see cref="WorkflowStartRequest.RouteOnly"/>, R-2690).</summary>
    Task<WorkflowStarted> ResubmitAsync(string documentType, Guid documentId, IReadOnlyDictionary<string, JsonElement> values, IReadOnlyCollection<string> routeOnly, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Opens a new request on a document whose request was returned, closing the returned one (slice S1.67a, review M1; additive). For a module whose document
/// changes hands between a return and the correction: the engine lets only the requester resubmit and keeps the first round's subjects (ruling Q7), so when
/// another person corrects the document, or the people it concerns changed, the module ends the returned request (status cancelled, with the reason in its
/// history; the module's outcome handler is not called, since the module itself asks) and starts a new one with the caller as requester and today's subjects,
/// in the module's own transaction. Refused with <c>errors.workflow.not_returned</c> when the document has no returned request.
/// </summary>
public interface IWorkflowRestart
{
    Task<WorkflowStarted> RestartReturnedAsync(WorkflowStartRequest request, string reason, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>How a request ended, as the module's outcome handler receives it.</summary>
public static class WorkflowOutcomes
{
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Returned = "returned";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// The end (or return) of a request: who decided, for whom, when and why. <see cref="Approvals"/> (slice S1.38a, CR-111 S1.38a detail) lists, for an
/// approved request, every step approval of its current round (since it was started or last resubmitted), in order, so a module that needs two
/// different people (maker-checker with dual approval, FR-HRM-PAY-13) can refuse a final decision when one person approved twice. Empty otherwise.
/// <see cref="WasReturned"/> (S1.99, R-3123; additive): the request had been sent back to its sender when it was cancelled. Nothing waits for a decision then, so a handler never refuses it: it ends the
/// draft the request belongs to, or does nothing when the return had already ended the document.
/// </summary>
public sealed record WorkflowOutcome(
    Guid InstanceId,
    string DocumentType,
    Guid DocumentId,
    Guid CompanyId,
    string Outcome,
    Guid DecidedBy,
    Guid? ActingFor,
    string? Comment,
    DateTimeOffset DecidedAt,
    IReadOnlyList<WorkflowApproval>? Approvals = null,
    bool WasReturned = false);

/// <summary>One approved step of a request: the step, the person who decided and, for a delegate, the person they acted for (slice S1.38a).</summary>
public sealed record WorkflowApproval(string StepKey, Guid ApprovedBy, Guid? ActingFor, DateTimeOffset ApprovedAt);

/// <summary>
/// A module's reaction to the end of its requests (ruling Q11). Called in the same transaction as the final decision, so
/// the document's status and the request never disagree: if the handler throws, the decision is rolled back. One handler
/// per document type.
/// </summary>
public interface IWorkflowOutcomeHandler
{
    string DocumentType { get; }

    Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// What a module asks of whoever approves a step of its requests (additive, G9, R-3526): asked on every approval of every step, also of the bulk check, before anything is written. A refusal is a
/// <see cref="WorkflowException"/>. Rejecting, sending back and asking are never stopped. An <see cref="IWorkflowOutcomeHandler"/> implements it beside its own work.
/// </summary>
public interface IWorkflowApprovalCheck
{
    Task CheckApprovalAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken);

    /// <summary>The same question with the person a delegate acts for (additive, X4, R-3959); a module that does not care who that is answers as without it.</summary>
    Task CheckApprovalAsync(Guid documentId, Guid companyId, Guid? actingFor, CancellationToken cancellationToken) => CheckApprovalAsync(documentId, companyId, cancellationToken);
}

/// <summary>Approver kinds the organisation directory answers (slice S1.10 ruling Q4).</summary>
public static class DirectoryKinds
{
    public const string Manager = "manager";
    public const string DepartmentHead = "department_head";
    public const string Position = "position";
}

/// <summary>
/// The questions about the organisation an approval route needs (KRN-WFL-02; slice S1.10 ruling Q4). Managers, department
/// heads and positions live in HR (D-10), so the HR module implements this (S1.20 manager and department head, S1.22
/// position); the kernel sees user ids only. Without it, a route using these kinds cannot be activated.
/// Every answer is as of a business date.
/// </summary>
public interface IApproverDirectory
{
    /// <summary>Whether the directory can answer the kind (<see cref="DirectoryKinds"/>).</summary>
    bool Supports(string kind);

    /// <summary>The user(s) <paramref name="levels"/> manager levels above the user (1 = line manager).</summary>
    Task<IReadOnlyList<Guid>> ManagersAsync(Guid userId, int levels, DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>
    /// The user(s) <paramref name="levels"/> manager levels above the document's subject, named by a reference the module understands
    /// (the HR module: the subject's employment id), as of the date (the engine passes today: the manager in post now, as leave does, CR-116). Works for a subject with no user (R-305, CR-116); an unknown or
    /// unmanaged subject answers nothing, never somebody else's manager.
    /// </summary>
    Task<IReadOnlyList<Guid>> ManagersOfSubjectAsync(string subject, int levels, DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>The head(s) of the user's department in the company.</summary>
    Task<IReadOnlyList<Guid>> DepartmentHeadsAsync(Guid userId, Guid companyId, DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>The users holding the position (a reference the HR module understands) in the company.</summary>
    Task<IReadOnlyList<Guid>> PositionHoldersAsync(string position, Guid companyId, DateOnly asOf, CancellationToken cancellationToken);
}

/// <summary>Field types a document type may declare for its route conditions (ruling Q5).</summary>
public static class WorkflowFieldTypes
{
    public const string Number = "number";
    public const string Money = "money";
    public const string Date = "date";
    public const string Text = "text";
    public const string Choice = "choice";
    public const string Bool = "bool";
    public const string Company = "company";
    public const string OrgUnit = "org_unit";
    public const string User = "user";

    public static IReadOnlyList<string> All { get; } = [Number, Money, Date, Text, Choice, Bool, Company, OrgUnit, User];
}

/// <summary>One field a document type offers to route conditions and approver resolution.</summary>
/// <remarks>
/// <paramref name="FieldClass"/> (S1.84a, R-2283; additive): <c>personal</c> or <c>restricted</c> when the value repeats a person's details (an address, a reason in their own words). The requester,
/// the people the request is about and its approvers read it; somebody else who may read requests does so only with a role that shows the values of a request (field <c>context</c> of
/// <c>wf.workflow_instances</c>). Such a field never stands in the title or the link, which everybody who sees the request reads.
/// <para><c>salary</c> (S1.93, R-2841; additive): an amount of pay. Whoever is asked to decide reads it while the request is theirs to decide, the requester when they typed it themselves
/// (<paramref name="Entered"/>), and everybody else only when the module says so (<see cref="IWorkflowAmountAccess"/>). Every answer that shows one is in the access log.</para>
/// </remarks>
public sealed record WorkflowField(string Name, string Type, IReadOnlyDictionary<string, string> Label, IReadOnlyList<string> Choices, string? FieldClass = null, bool Entered = false)
{
    /// <summary>
    /// The stored field this one repeats, as <c>table.column</c> (R-3252, additive; manifest <c>"of"</c>): the class a customer gives that field holds here too, for the values and for the title.
    /// </summary>
    public string? Of { get; init; }
}

/// <summary>
/// Whether the signed-in person may read the amounts of pay a request holds, by the module's own field rules for the very record (S1.93, R-2841): the kernel knows neither the person nor the
/// amount. A document type with a field of class <c>salary</c> has exactly one; without it the amounts stay hidden.
/// </summary>
public interface IWorkflowAmountAccess
{
    string DocumentType { get; }

    Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken);
}

/// <summary>
/// A document type a module sends for approval (slice S1.10 build item 1, ruling Q11), from the module's manifest
/// <c>Access/workflow.json</c>. <see cref="Title"/> and <see cref="Link"/> are templates with <c>{field}</c> and
/// <c>{document_id}</c> placeholders. <see cref="DefaultRoute"/> is the route format of <c>docs/registers/contracts.md</c>.
/// <see cref="Confidential"/> (S1.72a review H1, M1, R-1209; additive): the request may be seen and acted on only by the people its
/// route names. The administrators' monitor shows its title, link and status, never its subjects, values, history details,
/// comments or the people of its tasks; an administrator can neither cancel nor reassign it; nobody reassigns it; delegations
/// do not reach it; a late task never moves to another person (it stays open and overdue with its named
/// approver); and its route may use only <c>document_user</c> approvers with no fallback or escalation.
/// <see cref="TellSubjects"/> (review S1.71c H2, R-1751; additive, on unless the manifest says <c>"tell_subjects": false</c>): whether the people a request is about, when they did not make it
/// themselves, are told its outcome and may find it in the administrators' monitor. The requester always is.
/// <see cref="OwnCancelNotice"/> (S1.99, R-3122; additive, manifest <c>"own_cancel_notice"</c>): when an administrator cancels a request of this type something is left to do, so the module's own notice
/// tells the sender instead of the general one.
/// <see cref="TitleWhen"/> (CR-230, R-3236; additive, manifest <c>"title_when"</c>): another title for a request that has a value in the named field, for a thing that is counted in two ways.
/// </summary>
public sealed record WorkflowDocumentType(
    string Code,
    string Module,
    string EntitlementKey,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyList<WorkflowField> Fields,
    string CompanyField,
    IReadOnlyList<string> SubjectFields,
    IReadOnlyDictionary<string, string> Title,
    string Link,
    bool BulkApproval,
    bool RequiresApproval,
    string? DecidePermission,
    JsonElement DefaultRoute,
    string? SubjectEmploymentField = null,
    bool Confidential = false,
    bool TellSubjects = true,
    bool OwnCancelNotice = false,
    WorkflowTitleWhen? TitleWhen = null)
{
    /// <summary>The title without the fields that repeat a stored value (R-3252, additive; manifest <c>"closed_title"</c>): shown when a customer classed one of them, because everybody who sees the request reads its title.</summary>
    public IReadOnlyDictionary<string, string>? ClosedTitle { get; init; }

    /// <summary>Where the "sent back" notice leads the person who asked, when their page is not the approvers' (G14, additive; manifest <c>"requester_link"</c>).</summary>
    public string? RequesterLink { get; init; }

    /// <summary>
    /// The field that must name the requester for <see cref="RequesterLink"/> to hold (manifest <c>"requester_link_if"</c>, R-3758): a request somebody made for another person leads
    /// to the requester's sent requests instead, because their own page does not list it. Additive.
    /// </summary>
    public string? RequesterLinkIf { get; init; }
}

/// <summary>The title of a request that has a value in <paramref name="Field"/> (CR-230, R-3236), in English and Urdu, with the same placeholders as the ordinary title.</summary>
public sealed record WorkflowTitleWhen(string Field, IReadOnlyDictionary<string, string> Title);

/// <summary>A module's document types, registered by the host (like numbering's <c>IDocumentTypeSource</c>).</summary>
public interface IWorkflowDocumentTypeSource
{
    IReadOnlyList<WorkflowDocumentType> Types { get; }
}

/// <summary>A workflow rule refused the request; <see cref="Exception.Message"/> is a localization key (<c>errors.workflow.*</c>).</summary>
public sealed class WorkflowException : Exception
{
    public WorkflowException(string errorKey)
        : base(errorKey) => ErrorKey = errorKey;

    public WorkflowException(string errorKey, IReadOnlyList<string> details)
        : base(errorKey)
    {
        ErrorKey = errorKey;
        Details = details;
    }

    public string ErrorKey { get; }

    /// <summary>Further keys (for example the problems of a route check).</summary>
    public IReadOnlyList<string> Details { get; } = [];
}

/// <summary>
/// An action a module carries out when a route asks for it (FR-KRN-WFL-11, R-1716): set a field, make a document, run a job. It runs in the worker,
/// inside the transaction of the event, and is tried again when it fails; it is given no way to decide the request. No module offers one yet. Before the first
/// does (review S1.74 part c1 L6): it must be safe to run again, say whose rights it acts with, not start the route of the same document again, and write its
/// result to the request's history.
/// </summary>
public interface IWorkflowActionHandler
{
    string Code { get; }

    string DocumentType { get; }

    Task RunAsync(WorkflowActionRequest request, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);
}

public sealed record WorkflowActionRequest(Guid InstanceId, string DocumentType, Guid DocumentId, Guid CompanyId, string ActionKey);

/// <summary>Events of the engine in <c>wf.outbox_messages</c> (ruling Q15); S1.11 turns them into notices.</summary>
public static class WorkflowEvents
{
    public const string TaskAssigned = "kernel.workflow.task_assigned";
    public const string InfoRequested = "kernel.workflow.info_requested";
    public const string InstanceReturned = "kernel.workflow.instance_returned";
    public const string InstanceCompleted = "kernel.workflow.instance_completed";
    public const string VersionActivated = "kernel.workflow.version_activated";

    /// <summary>Automated actions of a route (FR-KRN-WFL-11): a notice to people, an event for the customer's webhooks, a module's own action.</summary>
    public const string AutomationNotice = "kernel.workflow.automation_notice";
    public const string AutomationWebhook = "kernel.workflow.automation_webhook";
    public const string AutomationHandler = "kernel.workflow.automation_handler";

    /// <summary>A task passed its time limit and moved to the next level (FR-XM-32, HRM-NTF-11; slice S1.10b, ruling Q9).</summary>
    public const string TaskEscalated = "kernel.workflow.task_escalated";

    /// <summary>A task is half way to its time limit and still open (part G12, R-3643); the payload names <c>recipients</c>.</summary>
    public const string TaskReminder = "kernel.workflow.task_reminder";
    public const string DefinitionDeactivated = "kernel.workflow.definition_deactivated";
}

/// <summary>
/// Permissions of the workflow endpoints (ruling Q14). The generated writes of the <c>wf.*</c> tables and of
/// <c>iam.delegations</c> are closed (CR-041); these codes stay because the purpose-built services use them.
/// </summary>
public static class WorkflowPermissions
{
    public const string RoutesRead = "wf.workflow_definitions.read";
    public const string RoutesUpdate = "wf.workflow_definitions.update";
    public const string TasksRead = "wf.workflow_tasks.read";
    public const string TasksDecide = "wf.workflow_tasks.update";
    public const string RequestsRead = "wf.workflow_instances.read";
    public const string DelegationsRead = "iam.delegations.read";
    public const string DelegationsCreate = "iam.delegations.create";
    public const string DelegationsUpdate = "iam.delegations.update";

    /// <summary>Pass any task of a request in the administrator's companies to another person (slice S1.10b, ruling Q13).</summary>
    public const string TasksReassign = "wf.workflow_tasks.reassign";

    /// <summary>Cancel a running or returned request of the administrator's companies, with a reason (ruling Q13).</summary>
    public const string RequestsCancel = "wf.workflow_instances.cancel";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(RoutesUpdate, "wf", "permissions.wf.workflow_definitions.update", false),
        new(TasksDecide, "wf", "permissions.wf.workflow_tasks.update", false),
        new(TasksReassign, "wf", "permissions.wf.workflow_tasks.reassign", false),
        new(RequestsCancel, "wf", "permissions.wf.workflow_instances.cancel", false),
        new(DelegationsCreate, "iam", "permissions.iam.delegations.create", false),
        new(DelegationsUpdate, "iam", "permissions.iam.delegations.update", false),
    ];
}

/// <summary>A task waiting for the person's decision (FR-XM-29).</summary>
public sealed record OpenApprovalTask(Guid TaskId, Guid InstanceId, string DocumentType, Guid DocumentId, Guid CompanyId, string StepKey, DateTimeOffset? DueAt);

/// <summary>A request of the person, or about the person, that has not ended (running, or returned for correction). <paramref name="Told"/>: the person made it, or its type tells its subjects (<see cref="WorkflowDocumentType.TellSubjects"/>).</summary>
public sealed record OpenApprovalRequest(Guid InstanceId, string DocumentType, Guid DocumentId, Guid CompanyId, string Status, Guid RequesterUserId, bool IsRequester, bool Told = true);

/// <summary>What is still open for one person in the approval engine.</summary>
public sealed record OpenApprovals(IReadOnlyList<OpenApprovalTask> TasksToDecide, IReadOnlyList<OpenApprovalRequest> OpenRequests)
{
    public bool Any => TasksToDecide.Count > 0 || OpenRequests.Count > 0;
}

/// <summary>
/// Questions other modules ask the approval engine (slice S1.10b, ruling Q13). Final settlement (S1.25) is blocked while a
/// person has open approvals (FR-XM-29): tasks they must still decide, and requests they raised or that are about them.
/// Every document type is counted, licensed or not. Read on the caller's transaction when given.
/// </summary>
public interface IWorkflowQueries
{
    Task<OpenApprovals> OpenApprovalsOfAsync(Guid userId, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Whether a task of the document waits for the signed-in person now, by the very rule of their inbox: assigned to them, delegated to them, or a queue of a role they
    /// hold; never their own request (additive, G10, FR-HRM-ATT-12, R-3559).
    /// </summary>
    Task<bool> AwaitsCallerAsync(string documentType, Guid documentId, CancellationToken cancellationToken);

    /// <summary>Everybody who approved a step of the document's requests, in any round, and whoever they acted for (additive, X3, R-3349): who may not also do what the approval allows.</summary>
    Task<IReadOnlySet<Guid>> ApproversOfAsync(string documentType, Guid documentId, CancellationToken cancellationToken);
}

/// <summary>
/// Hands one open approval task to another person (additive, slice S1.43 CR-099 S1.43 detail; FR-XM-29: a leaver's pending approvals are reassigned before the final
/// settlement completes). The same reassignment as <c>POST /api/wf/tasks/{id}/reassign</c>: the acting user is the task's assignee (or their delegate) or an administrator
/// holding <c>wf.workflow_tasks.reassign</c> for the request's company; the new person must be eligible and a reason is required. It runs in the engine's own transaction.
/// Answers null when the task was handed over, otherwise the refusal's localization key (never throws for a refusal).
/// </summary>
public interface IWorkflowTaskHandover
{
    Task<string?> ReassignAsync(Guid taskId, Guid toUserId, string reason, CancellationToken cancellationToken);
}
