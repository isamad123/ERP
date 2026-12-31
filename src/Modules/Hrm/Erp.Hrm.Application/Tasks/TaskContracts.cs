using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Tasks;

/// <summary>A new task type, or the next version of one (FR-HRM-TFA-07, -37, -41, -63). The JSON parts are read by <see cref="TaskRules"/>.</summary>
public sealed record TaskTypeWrite(
    Guid? CompanyId,
    string? Code,
    JsonElement? Name,
    string? Description,
    JsonElement? LocationPolicy,
    JsonElement? EvidenceRules,
    JsonElement? Checkpoints,
    bool? CheckpointsOrdered,
    string? CompletionMode,
    string? ReviewerRule,
    bool? FieldDuty,
    int? EvidenceRetentionMonths,
    long? RowVersion);

/// <summary>A new task template, or the next version of one (FR-HRM-TFA-08).</summary>
public sealed record TaskTemplateWrite(
    Guid? CompanyId,
    string? Code,
    JsonElement? Name,
    string? TypeCode,
    string? Title,
    string? Instructions,
    string? Deliverables,
    string? Priority,
    int? ExpectedMinutes,
    JsonElement? Checkpoints,
    JsonElement? EvidenceRules,
    string? ReviewerRule,
    long? RowVersion);

/// <summary>Retiring a type or template version (no new task is made from it; tasks keep it).</summary>
public sealed record TaskSetupRetire(long? RowVersion);

/// <summary>
/// The configuration package of a company's task types and templates (FR-HRM-TFA-66): the export's JSON (<c>format</c> <c>erp.task-setup/1</c>), imported as new
/// versions; <paramref name="Preview"/> answers what would change and writes nothing.
/// </summary>
public sealed record TaskSetupImport(Guid? CompanyId, JsonElement? Package, bool? Preview);

/// <summary>An assigned location: an attendance site, or a point with a radius (FR-HRM-TFA-40).</summary>
public sealed record TaskPlaceWrite(Guid? SiteId, decimal? Latitude, decimal? Longitude, decimal? RadiusM);

/// <summary>A new draft task, or a change of a draft (FR-HRM-TFA-01, -03, -04, -06).</summary>
public sealed record TaskWrite(
    Guid? CompanyId,
    string? TypeCode,
    string? TemplateCode,
    string? Title,
    string? Description,
    string? Instructions,
    string? Deliverables,
    string? Priority,
    DateOnly? StartDate,
    DateTimeOffset? DueAt,
    int? ExpectedMinutes,
    Guid? OrgUnitId,
    Guid? LocationId,
    Guid? ProjectRef,
    string? ReviewerRule,
    Guid? ReviewerEmploymentId,
    string? CompletionMode,
    JsonElement? LocationPolicy,
    JsonElement? Checkpoints,
    bool? CheckpointsOrdered,
    TaskPlaceWrite? AssignedLocation,
    IReadOnlyList<Guid>? DependsOn,
    bool? BlockStart,
    JsonElement? Custom,
    long? RowVersion,
    string? ActivityCode = null);

/// <summary>Who to assign: one employee (<c>employee</c>, the employment), the direct team of a manager (<c>team</c>, the manager's employment) or a department (<c>department</c>, the unit).</summary>
public sealed record TaskAssigneeWrite(string? Kind, Guid? Id);

/// <summary>Assigning a draft (FR-HRM-TFA-02, -09, -10, -11, -69): the people, expanded and frozen when assigned.</summary>
public sealed record TaskAssignment(IReadOnlyList<TaskAssigneeWrite>? Assignees, long? RowVersion);

/// <summary>Giving one assignee's part to another person (FR-HRM-TFA-14).</summary>
public sealed record TaskReassignment(Guid? FromEmploymentId, Guid? ToEmploymentId, string? Reason, long? RowVersion);

/// <summary>A status change by its action, with the reason or comment the status model asks for.</summary>
public sealed record TaskAct(string? Reason, string? Comment, long? RowVersion);

/// <summary>The position a phone reported at a task event (FR-HRM-TFA-39): <c>ok</c> with latitude, longitude and accuracy, or <c>unavailable</c>/<c>services_disabled</c>.</summary>
public sealed record TaskLocationWrite(string? Status, decimal? Latitude, decimal? Longitude, decimal? AccuracyM, bool? MockLocation, string? Reason);

/// <summary>The assignee's start of the task (FR-HRM-TFA-27): the start event, with a location when the task asks for one.</summary>
public sealed record TaskStart(TaskLocationWrite? Location, long? RowVersion);

/// <summary>A progress update (FR-HRM-TFA-27, -28): a comment, time spent and answers, with a location when the task asks for one.</summary>
public sealed record TaskProgress(string? Comment, int? WorkMinutes, JsonElement? Answers, TaskLocationWrite? Location);

/// <summary>Completing a checkpoint (FR-HRM-TFA-30) with a note and a location when asked.</summary>
public sealed record TaskCheckpointDone(string? Note, TaskLocationWrite? Location);

/// <summary>
/// The submission for review (FR-HRM-TFA-19, -29, -31): a summary, time spent, checklist answers, the evidence files (attachments of the task uploaded by an
/// assignee), the recipient's signature (an image attached to the task) with the signer's typed name, and a location when asked.
/// </summary>
public sealed record TaskSubmit(
    string? Summary,
    int? WorkMinutes,
    JsonElement? Answers,
    IReadOnlyList<Guid>? FileIds,
    Guid? SignatureFileId,
    string? RecipientName,
    TaskLocationWrite? Location,
    long? RowVersion);

/// <summary>The assignee's report that the task cannot be performed (FR-HRM-TFA-36): a reason of the option list <c>hrm.task_blockers</c> and a comment.</summary>
public sealed record TaskCannotPerform(string? Blocker, string? Comment);

/// <summary>A comment between reviewer and assignee (FR-HRM-TFA-53): <c>all</c> (everyone who sees the task) or <c>reviewers</c> (not the assignee).</summary>
public sealed record TaskComment(string? Text, string? Visibility);

/// <summary>A filter of task lists (FR-HRM-TFA-25, -45, -67): company, status, priority, due date range (company dates, both ends included), overdue only, an assignee, a type, the task's location or unit, who assigned it, text in the title or number, a page.</summary>
public sealed record TaskQuery(
    Guid? CompanyId, string? Status, bool? Overdue, Guid? EmploymentId, string? TypeCode, string? Search, int? Limit, int? Offset,
    string? Priority = null, DateOnly? DueFrom = null, DateOnly? DueTo = null, Guid? LocationId = null, Guid? OrgUnitId = null, Guid? AssignerUserId = null);

/// <summary>A field-duty assignment of attendance mode D (FR-HRM-ATT-39): the employee, dates, the sites and optionally an area, and the task it is for.</summary>
public sealed record FieldDutyWrite(Guid? EmploymentId, DateOnly? ValidFrom, DateOnly? ValidTo, IReadOnlyList<Guid>? SiteIds, TaskPlaceWrite? Area, Guid? TaskId, string? Note);

/// <summary>Cancelling a field-duty assignment with a reason.</summary>
public sealed record FieldDutyCancel(string? Reason, long? RowVersion);

/// <summary>Task types and templates (slice S1.67a Build item 1; FR-HRM-TFA-05, -07, -08, -65, -66): versioned configuration, exported and imported as a package.</summary>
public interface ITaskSetupService
{
    Task<PeopleResult> TypesAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken);

    Task<PeopleResult> TypeAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateTypeAsync(TaskTypeWrite write, CancellationToken cancellationToken);

    /// <summary>The next version of the type: the version named must be the active one; it becomes superseded.</summary>
    Task<PeopleResult> NewTypeVersionAsync(Guid id, TaskTypeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireTypeAsync(Guid id, TaskSetupRetire retire, CancellationToken cancellationToken);

    Task<PeopleResult> TemplatesAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken);

    Task<PeopleResult> TemplateAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateTemplateAsync(TaskTemplateWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> NewTemplateVersionAsync(Guid id, TaskTemplateWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireTemplateAsync(Guid id, TaskSetupRetire retire, CancellationToken cancellationToken);

    Task<PeopleResult> ExportAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> ImportAsync(TaskSetupImport import, CancellationToken cancellationToken);
}

/// <summary>
/// Tasks (slice S1.67a Build items 2 to 6; FR-HRM-TFA-01 to -36, -45, -48, -49, -53, -69): drafts, assignment within the data scope, reassignment, every status change
/// through the one state machine under a row lock with its history, the assignee's work (acknowledge, start, progress, checkpoints, submit, cannot perform, rework;
/// mobile commands with receipts), submission for review through the workflow, comments and the reads.
/// </summary>
public interface ITaskService
{
    Task<PeopleResult> CreateAsync(TaskWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateDraftAsync(Guid id, TaskWrite write, CancellationToken cancellationToken);

    /// <summary>Who the assignment would reach and the warnings about their leave, rest days and workload (FR-HRM-TFA-10); writes nothing.</summary>
    Task<PeopleResult> CheckAssignmentAsync(Guid id, TaskAssignment assignment, CancellationToken cancellationToken);

    Task<PeopleResult> AssignAsync(Guid id, TaskAssignment assignment, CancellationToken cancellationToken);

    Task<PeopleResult> ReassignAsync(Guid id, TaskReassignment reassignment, CancellationToken cancellationToken);

    /// <summary>A status change by a manager, the creator or the assignee: <c>cancel</c>, <c>hold</c>, <c>resume</c>, <c>close</c>, <c>reopen</c>, <c>acknowledge</c>, <c>rework</c>.</summary>
    Task<PeopleResult> ActAsync(Guid id, string action, TaskAct act, CancellationToken cancellationToken);

    Task<PeopleResult> StartAsync(Guid id, TaskStart start, CancellationToken cancellationToken);

    Task<PeopleResult> ProgressAsync(Guid id, TaskProgress progress, CancellationToken cancellationToken);

    Task<PeopleResult> CompleteCheckpointAsync(Guid id, Guid checkpointId, TaskCheckpointDone done, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, TaskSubmit submit, CancellationToken cancellationToken);

    Task<PeopleResult> CannotPerformAsync(Guid id, TaskCannotPerform report, CancellationToken cancellationToken);

    /// <summary>The reasons an assignee may give when a task cannot be performed (the option list <c>hrm.task_blockers</c>, FR-HRM-TFA-36): configuration, no personal data, read by anyone who may act on tasks (S1.67c, R-1130).</summary>
    Task<PeopleResult> BlockersAsync(CancellationToken cancellationToken);

    /// <summary>The business activities a task may be given (the option list <c>hrm.task_activities</c>, FR-HRM-TFA-03, G11): configuration, no personal data, read by those who make tasks.</summary>
    Task<PeopleResult> ActivitiesAsync(CancellationToken cancellationToken);

    Task<PeopleResult> CommentAsync(Guid id, TaskComment comment, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(TaskQuery query, CancellationToken cancellationToken);

    /// <summary>The caller's own tasks (FR-HRM-TFA-25, -33).</summary>
    Task<PeopleResult> MineAsync(TaskQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The task's history (FR-HRM-TFA-17, -33, -49): every status change, progress, checkpoint, comment and evidence mark the caller may see.</summary>
    Task<PeopleResult> HistoryAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The submissions with their evidence files and signature (FR-HRM-TFA-46): the assignee, the reviewer and holders of the evidence permission in scope.</summary>
    Task<PeopleResult> SubmissionsAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Field-duty assignments of attendance mode D (slice S1.67a Build item 9; FR-HRM-ATT-39).</summary>
public interface IFieldDutyService
{
    Task<PeopleResult> ListAsync(Guid? employmentId, Guid? companyId, CancellationToken cancellationToken);

    /// <summary>Id, code and name of the sites a field duty in the company may name (G25).</summary>
    Task<PeopleResult> SitesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(FieldDutyWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, FieldDutyCancel cancel, CancellationToken cancellationToken);
}

/// <summary>The filter of the task map (FR-HRM-TFA-47, -52, -54): a company, the task's location or unit, the event dates, a result or event kind; <c>Detail</c> asks for single event points.</summary>
public sealed record TaskMapQuery(Guid? CompanyId, Guid? LocationId, Guid? OrgUnitId, DateOnly? From, DateOnly? To, string? Result, string? EventKind, bool? Detail, int? Limit)
{
    /// <summary>Asks for the map for senior management where the caller may also read the ordinary one, of the team or of the tasks they reach (G35, R-3949).</summary>
    public bool Senior { get; init; }
}

/// <summary>
/// What the signed-in assignee, the task's supervisors and reviewers, and the map and analytics permissions let others see (slice S1.67b items 12, 13, 16; FR-HRM-TFA-25, -33,
/// -45, -47, -49, -52, -54, -57, -67, -68): the page "what my supervisor can see", an employee's activity history inside the caller's scope, the aggregated task map and its
/// single points, and the explicit "refresh assignees" of a team or department assignment (finding 8).
/// </summary>
public interface ITaskInsight
{
    /// <summary>The page "who sees what of this task" for one of its assignees (TFA-68): each item of <see cref="TaskVisibilityRules.Items"/> with the people it is shown to.</summary>
    Task<PeopleResult> VisibilityAsync(Guid taskId, CancellationToken cancellationToken);

    /// <summary>One person's task activity (TFA-49, -57): the person themself (no employment named: the caller's own), or a holder of <c>hrm.tasks.analytics_individual</c> whose scope covers them.</summary>
    Task<PeopleResult> ActivityAsync(Guid? employmentId, DateOnly? firstDay, DateOnly? lastDay, int? limit, int? offset, CancellationToken cancellationToken);

    /// <summary>The map of task events: aggregated by area by default (a cell count by result), single points only with <c>hrm.tasks.view_location</c> in scope (every view logged).</summary>
    Task<PeopleResult> MapAsync(TaskMapQuery query, CancellationToken cancellationToken);

    /// <summary>Adds the people who joined a team or department since it was assigned (finding 8): the same checks as an assignment; nobody is removed or added twice.</summary>
    Task<PeopleResult> RefreshAssigneesAsync(Guid taskId, TaskRefresh refresh, CancellationToken cancellationToken);

    /// <summary>
    /// The caller's own recorded task events of one task (slice S1.70b item 10, finding 6; FR-HRM-MOB-92, the ATT-79 pattern): only an active assignee asks, only their own events of
    /// that task, each with the server's verdict and their own position while the company keeps it (every answer that shows one is written to the access log). Nobody else's point.
    /// </summary>
    Task<PeopleResult> MyLocationsAsync(Guid taskId, CancellationToken cancellationToken);
}

/// <summary>The "refresh assignees" action: only the row version the caller saw.</summary>
public sealed record TaskRefresh(long? RowVersion);

/// <summary>A task report's filter (FR-HRM-TFA-55): company, creation dates, unit, branch, location, type, one employee, how to group, a search and a page.</summary>
public sealed record TaskReportQuery(
    Guid? CompanyId, DateOnly? From, DateOnly? To, Guid? UnitId, Guid? BranchId, Guid? LocationId, string? TypeCode, Guid? EmploymentId, string? GroupBy, string? Search, int? Limit, int? Offset);

/// <summary>One column of a task report as the export lists it.</summary>
public sealed record TaskReportColumn(string Key, string JsonName, string? FieldClass);

/// <summary>The seven task reports of section 13A.2 (slice S1.67b item 14; FR-HRM-TFA-55 to -58, RPT-06).</summary>
public interface ITaskReportService
{
    /// <summary>One report: its definitions (what each measure means, TFA-56), its rows (aggregated by default) and the page.</summary>
    Task<PeopleResult> RunAsync(string code, TaskReportQuery query, CancellationToken cancellationToken);

    /// <summary>The rows of a report for the export engine (as the caller): rows as JSON objects with the columns of <see cref="ColumnsOf"/>, from <paramref name="offset"/>.</summary>
    Task<(IReadOnlyList<System.Text.Json.Nodes.JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, TaskReportQuery query, int offset, int limit, CancellationToken cancellationToken);

    IReadOnlyList<TaskReportColumn>? ColumnsOf(string code);
}
