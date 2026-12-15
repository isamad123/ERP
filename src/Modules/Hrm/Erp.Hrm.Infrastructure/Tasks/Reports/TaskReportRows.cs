using System.ComponentModel.DataAnnotations.Schema;

namespace Erp.Hrm.Infrastructure.Tasks.Reports;

// The rows of the read-only task reporting views of slice S1.67b (rules.yaml functions hrm.rpt_tfa_*). Each class mirrors the columns of one view, by name. None has a position,
// a comment, a reason, an answer or a file (FR-HRM-TFA-56, -62); a unit test reads the classes and the views.

/// <summary>A task and one of its active assignees (view <c>hrm.rpt_tfa_tasks</c>).</summary>
internal sealed class TaskRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("task_id")] public Guid TaskId { get; set; }
    [Column("task_no")] public string TaskNo { get; set; } = string.Empty;
    [Column("type_code")] public string TypeCode { get; set; } = string.Empty;
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("priority")] public string Priority { get; set; } = string.Empty;
    [Column("due_at")] public DateTimeOffset? DueAt { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("acknowledged_at")] public DateTimeOffset? AcknowledgedAt { get; set; }
    [Column("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [Column("submitted_at")] public DateTimeOffset? SubmittedAt { get; set; }
    [Column("completed_at")] public DateTimeOffset? CompletedAt { get; set; }
    [Column("closed_at")] public DateTimeOffset? ClosedAt { get; set; }
    [Column("closure_reason")] public string? ClosureReason { get; set; }
    [Column("rework_count")] public int ReworkCount { get; set; }
    [Column("assigner_user_id")] public Guid? AssignerUserId { get; set; }
    [Column("reviewer_employment_id")] public Guid? ReviewerEmploymentId { get; set; }
    [Column("task_org_unit_id")] public Guid? TaskOrgUnitId { get; set; }
    [Column("task_location_id")] public Guid? TaskLocationId { get; set; }
    [Column("assignee_id")] public Guid AssigneeId { get; set; }
    [Column("assigned_at")] public DateTimeOffset AssignedAt { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("manager_employment_id")] public Guid? ManagerEmploymentId { get; set; }
}

/// <summary>A submission and its decision (view <c>hrm.rpt_tfa_submissions</c>).</summary>
internal sealed class SubmissionRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("task_id")] public Guid TaskId { get; set; }
    [Column("task_no")] public string TaskNo { get; set; } = string.Empty;
    [Column("type_code")] public string TypeCode { get; set; } = string.Empty;
    [Column("revision_no")] public int RevisionNo { get; set; }
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("submitted_at")] public DateTimeOffset SubmittedAt { get; set; }
    [Column("decided_at")] public DateTimeOffset? DecidedAt { get; set; }
    [Column("decided_by")] public Guid? DecidedBy { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("reviewer_employment_id")] public Guid? ReviewerEmploymentId { get; set; }
    [Column("task_org_unit_id")] public Guid? TaskOrgUnitId { get; set; }
    [Column("task_location_id")] public Guid? TaskLocationId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
}

/// <summary>A status change, assignment, progress or checkpoint mark of a task an employee is or was an assignee of (view <c>hrm.rpt_tfa_activity</c>).</summary>
internal sealed class ActivityRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("task_id")] public Guid TaskId { get; set; }
    [Column("task_no")] public string TaskNo { get; set; } = string.Empty;
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("captured_at")] public DateTimeOffset CapturedAt { get; set; }
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("from_status")] public string? FromStatus { get; set; }
    [Column("to_status")] public string? ToStatus { get; set; }
    [Column("work_minutes")] public int? WorkMinutes { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
}

/// <summary>The judged result of a task event (view <c>hrm.rpt_tfa_events</c>): no position, no distance.</summary>
internal sealed class EventRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("task_id")] public Guid TaskId { get; set; }
    [Column("task_no")] public string TaskNo { get; set; } = string.Empty;
    [Column("type_code")] public string TypeCode { get; set; } = string.Empty;
    [Column("event_date")] public DateOnly EventDate { get; set; }
    [Column("task_event_kind")] public string? TaskEventKind { get; set; }
    [Column("result")] public string Result { get; set; } = string.Empty;
    [Column("site_id")] public Guid? SiteId { get; set; }
    [Column("grid_cell")] public string? GridCell { get; set; }
    [Column("task_org_unit_id")] public Guid? TaskOrgUnitId { get; set; }
    [Column("task_location_id")] public Guid? TaskLocationId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
}
