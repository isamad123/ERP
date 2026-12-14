namespace Erp.Hrm.Contracts.Tasks;

/// <summary>
/// The permissions of field tasks (slice S1.67a; FR-HRM-TFA-09, -45, -69, ROL-03, R-993). Every one is hand-written: the task tables have no generated API (R-992).
/// Reading a task and acting on it as a manager are judged by the data scope of the permission over the task's assignees; the assignee acts on their own task with
/// <see cref="Update"/> (scope own).
/// </summary>
public static class TaskPermissions
{
    public const string Read = "hrm.tasks.read";
    public const string Create = "hrm.tasks.create";
    public const string Assign = "hrm.tasks.assign";
    public const string AssignCrossEntity = "hrm.tasks.assign_cross_entity";
    public const string Review = "hrm.tasks.review";
    public const string Reopen = "hrm.tasks.reopen";
    public const string Cancel = "hrm.tasks.cancel";
    public const string Update = "hrm.tasks.update";
    public const string ViewEvidence = "hrm.tasks.view_evidence";
    public const string TypesManage = "hrm.task_types.manage";
    public const string TemplatesManage = "hrm.task_templates.manage";
    public const string FieldDutyRead = "hrm.field_duty_assignments.read";
    public const string FieldDutyManage = "hrm.field_duty_assignments.manage";

    /// <summary>The codes of the HR permission manifest this slice adds.</summary>
    public static IReadOnlyList<string> HandWritten { get; } =
        [Read, Create, Assign, AssignCrossEntity, Review, Reopen, Cancel, Update, ViewEvidence, TypesManage, TemplatesManage, FieldDutyRead, FieldDutyManage];
}

/// <summary>Codes field tasks share with the kernel, the phone app and the web (slice S1.67a).</summary>
public static class TaskNames
{
    public const string Entitlement = "hrm.tasks";
    public const string ReviewDocumentType = "hrm.task_review";
    public const string NumberType = "hrm.task_no";

    /// <summary>The owner type of a task's files: reference documents of the assigner and evidence of the assignee (R-995).</summary>
    public const string OwnerType = "hrm.tasks";

    public const string BlockerList = "hrm.task_blockers";
    public const string AggregateType = "hrm.task";

    /// <summary>The sealed assigned point of a task (R-791 pattern: a workplace, no field class).</summary>
    public const string AssignedPointPurpose = "hrm.tasks.assigned_point";
    public const string FieldDutyAreaPurpose = "hrm.field_duty_assignments.area_point";

    /// <summary>The phone's sync entity of tasks: the server's version wins (FR-HRM-OFF-07).</summary>
    public const string SyncEntity = "hrm.tasks";

    public const string AcknowledgeCommand = "hrm.task.acknowledge";
    public const string StartCommand = "hrm.task.start";
    public const string ProgressCommand = "hrm.task.progress";
    public const string CheckpointCommand = "hrm.task.checkpoint";
    public const string SubmitCommand = "hrm.task.submit";
    public const string CannotPerformCommand = "hrm.task.cannot_perform";
    public const string HoldCommand = "hrm.task.hold";
    public const string ResumeCommand = "hrm.task.resume";
    public const string ReworkCommand = "hrm.task.rework";

    /// <summary>Kinds of a task's files (the attachment's document type).</summary>
    public const string ReferenceDocument = "task_reference";
    public const string EvidencePhoto = "task_photo";
    public const string EvidenceDocument = "task_document";
    public const string Signature = "task_signature";

    public static IReadOnlyList<string> FileKinds { get; } = [ReferenceDocument, EvidencePhoto, EvidenceDocument, Signature];

    /// <summary>Outbox events (ids and codes only; notifications of part b read them).</summary>
    public const string AssignedEvent = "hrm.task.assigned";
    public const string SubmittedEvent = "hrm.task.submitted";
    public const string ReviewedEvent = "hrm.task.reviewed";
    public const string ClosedEvent = "hrm.task.closed";
    public const string ReassignFlaggedEvent = "hrm.task.reassign_flagged";
    public const string CannotPerformEvent = "hrm.task.cannot_perform";
}
