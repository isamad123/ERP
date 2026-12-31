using System.ComponentModel.DataAnnotations.Schema;

namespace Erp.Hrm.Infrastructure.Attendance.Reports;

// The rows of the read-only reporting views of slice S1.30b (rules.yaml functions hrm.rpt_att_*). Each class mirrors the columns of one view, by name; none has a pay
// or salary member (FR-HRM-GHR-06; a unit test reads the classes and the catalogue). The members mapped from "on_date" are the report's date column for the date filter.

internal sealed class MusterRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("day_id")] public Guid DayId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("shift_id")] public Guid? ShiftId { get; set; }
    [Column("day_type")] public string DayType { get; set; } = string.Empty;
    [Column("result")] public string Result { get; set; } = string.Empty;
    [Column("first_in")] public DateTimeOffset? FirstIn { get; set; }
    [Column("last_out")] public DateTimeOffset? LastOut { get; set; }
    [Column("worked_minutes")] public int WorkedMinutes { get; set; }
    [Column("late_minutes")] public int LateMinutes { get; set; }
    [Column("early_minutes")] public int EarlyMinutes { get; set; }
    [Column("overtime_minutes")] public int OvertimeMinutes { get; set; }
}

internal sealed class MonthlyRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("month")] public DateOnly Month { get; set; }
    [Column("present_days")] public long PresentDays { get; set; }
    [Column("absent_days")] public long AbsentDays { get; set; }
    [Column("late_days")] public long LateDays { get; set; }
    [Column("half_days")] public long HalfDays { get; set; }
    [Column("leave_days")] public long LeaveDays { get; set; }
    [Column("holiday_days")] public long HolidayDays { get; set; }
    [Column("weekly_off_days")] public long WeeklyOffDays { get; set; }
    [Column("duty_days")] public long DutyDays { get; set; }
    [Column("incomplete_days")] public long IncompleteDays { get; set; }
    [Column("worked_minutes")] public long WorkedMinutes { get; set; }
    [Column("late_minutes")] public long LateMinutes { get; set; }
    [Column("early_minutes")] public long EarlyMinutes { get; set; }
    [Column("overtime_minutes")] public long OvertimeMinutes { get; set; }
}

internal sealed class AbsenteeismRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("month")] public DateOnly Month { get; set; }
    [Column("scheduled_days")] public long ScheduledDays { get; set; }
    [Column("absent_days")] public long AbsentDays { get; set; }
    [Column("half_days")] public long HalfDays { get; set; }
    [Column("late_days")] public long LateDays { get; set; }
    [Column("absence_percent")] public decimal? AbsencePercent { get; set; }
}

internal sealed class LateEarlyRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("day_id")] public Guid DayId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("shift_id")] public Guid? ShiftId { get; set; }
    [Column("result")] public string Result { get; set; } = string.Empty;
    [Column("first_in")] public DateTimeOffset? FirstIn { get; set; }
    [Column("last_out")] public DateTimeOffset? LastOut { get; set; }
    [Column("late_minutes")] public int LateMinutes { get; set; }
    [Column("early_minutes")] public int EarlyMinutes { get; set; }
}

internal sealed class PunchRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("event_id")] public Guid EventId { get; set; }
    [Column("event_date")] public DateOnly EventDate { get; set; }
    [Column("event_at")] public DateTimeOffset EventAt { get; set; }
    [Column("direction")] public string Direction { get; set; } = string.Empty;
    [Column("source")] public string Source { get; set; } = string.Empty;
    [Column("device_id")] public Guid? DeviceId { get; set; }
    [Column("device_serial_no")] public string? DeviceSerialNo { get; set; }
    [Column("received_at")] public DateTimeOffset ReceivedAt { get; set; }
    [Column("is_duplicate")] public bool IsDuplicate { get; set; }
    [Column("supersedes_event_id")] public Guid? SupersedesEventId { get; set; }
}

internal sealed class DeviceRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("device_id")] public Guid DeviceId { get; set; }
    [Column("location_id")] public Guid LocationId { get; set; }
    [Column("serial_no")] public string SerialNo { get; set; } = string.Empty;
    [Column("model")] public string? Model { get; set; }
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("last_seen_at")] public DateTimeOffset? LastSeenAt { get; set; }
    [Column("last_sync_at")] public DateTimeOffset? LastSyncAt { get; set; }
    [Column("last_error")] public string? LastError { get; set; }
    [Column("sync_cursor_at")] public DateTimeOffset? SyncCursorAt { get; set; }
    [Column("open_unmapped_punches")] public long OpenUnmappedPunches { get; set; }
}

internal sealed class ExceptionRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("exception_id")] public Guid ExceptionId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("attendance_day_id")] public Guid? AttendanceDayId { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whole days from the work date to the company's today (set after reading; not a view column).</summary>
    [NotMapped] public int AgeDays { get; set; }
}

/// <summary>A row of <c>hrm.rpt_att_overtime</c> (G10, FR-HRM-ATT-19, R-3561): one overtime entry; minutes and state, no rate and no amount.</summary>
internal sealed class OvertimeRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("overtime_id")] public Guid OvertimeId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("day_type")] public string DayType { get; set; } = string.Empty;
    [Column("worked_minutes")] public int WorkedMinutes { get; set; }
    [Column("requested_minutes")] public int? RequestedMinutes { get; set; }
    [Column("approved_minutes")] public int? ApprovedMinutes { get; set; }
    [Column("comp_off_minutes")] public int? CompOffMinutes { get; set; }
    [Column("status")] public string Status { get; set; } = string.Empty;
}

/// <summary>A row of <c>hrm.rpt_att_location_site_days</c> (slice S1.64c, FR-HRM-RPT-09, R-978): counts of phone punches per company, site and day; no position, cell or person.</summary>
internal sealed class LocationSiteRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("site_id")] public Guid? SiteId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("event_date")] public DateOnly EventDate { get; set; }
    [Column("punches")] public long Punches { get; set; }
    [Column("people")] public long People { get; set; }
    [Column("inside")] public long Inside { get; set; }
    [Column("outside")] public long Outside { get; set; }
    [Column("accuracy_insufficient")] public long AccuracyInsufficient { get; set; }
    [Column("unavailable")] public long Unavailable { get; set; }
    [Column("suspect")] public long Suspect { get; set; }
    [Column("exceptions")] public long Exceptions { get; set; }
    [Column("sent_later")] public long SentLater { get; set; }
    [Column("at_field_duty")] public long AtFieldDuty { get; set; }
}

/// <summary>A row of <c>hrm.rpt_att_location_weeks</c> (slice S1.64c, FR-HRM-RPT-10, R-978): punches and the exception rate per company, site and week (Monday).</summary>
internal sealed class LocationWeekRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("site_id")] public Guid? SiteId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("week_start")] public DateOnly WeekStart { get; set; }
    [Column("punches")] public long Punches { get; set; }
    [Column("people")] public long People { get; set; }
    [Column("exceptions")] public long Exceptions { get; set; }
    [Column("exception_share")] public decimal ExceptionShare { get; set; }
}

/// <summary>A row of <c>hrm.rpt_att_corrections</c> (G35, FR-HRM-RPT-05, R-3944): one correction request, its state and how long the decision took. The reason somebody typed is not in it.</summary>
internal sealed class CorrectionRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("request_id")] public Guid RequestId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("requested_at")] public DateTimeOffset RequestedAt { get; set; }
    [Column("decided_at")] public DateTimeOffset? DecidedAt { get; set; }
    [Column("decision_hours")] public decimal? DecisionHours { get; set; }
    [Column("decided_by_no")] public string? DecidedByNo { get; set; }

    /// <summary>For a request that still waits, the whole days since it was made (company dates); set after reading, not a view column.</summary>
    [NotMapped] public int? AgeDays { get; set; }
}

/// <summary>
/// A row of <c>hrm.rpt_att_field_duty</c> (G35, FR-HRM-RPT-05, FR-HRM-ATT-39, R-3945): an assignment, or a request for field duty that has not become one. Its places are the work locations of its sites; that it
/// allows an area is said without saying where (no position).
/// </summary>
internal sealed class FieldDutyRow : Erp.Hrm.Infrastructure.Reports.INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("duty_id")] public Guid DutyId { get; set; }

    /// <summary>Whether the row is a request (<c>hrm.duty_requests</c>), judged by the reader's grant on requests, or an assignment.</summary>
    [Column("from_request"), System.Text.Json.Serialization.JsonIgnore] public bool FromRequest { get; set; }
    [Column("origin")] public string Origin { get; set; } = string.Empty;
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("first_day")] public DateOnly FirstDay { get; set; }
    [Column("last_day")] public DateOnly? LastDay { get; set; }

    /// <summary>The two moments of a request; the days above are set from them in the company's zone after reading (R-3180).</summary>
    [Column("start_at"), System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? StartAt { get; set; }
    [Column("end_at"), System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? EndAt { get; set; }
    [Column("duty_location_ids")] public Guid[] DutyLocationIds { get; set; } = [];
    [Column("has_area")] public bool HasArea { get; set; }
    [Column("attended_days")] public long? AttendedDays { get; set; }
    [Column("absent_days")] public long? AbsentDays { get; set; }
}

/// <summary>A row of <c>hrm.rpt_att_place_days</c> (G35, FR-HRM-RPT-05, R-3946): how many people had each result at a place on a day; no person and no position.</summary>
internal sealed class PlaceDayRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("people")] public long People { get; set; }
    [Column("present")] public long Present { get; set; }
    [Column("late")] public long Late { get; set; }
    [Column("half_day")] public long HalfDay { get; set; }
    [Column("absent")] public long Absent { get; set; }
    [Column("on_leave")] public long OnLeave { get; set; }
    [Column("on_duty")] public long OnDuty { get; set; }
    [Column("holiday")] public long Holiday { get; set; }
    [Column("weekly_off")] public long WeeklyOff { get; set; }
    [Column("incomplete")] public long Incomplete { get; set; }
    [Column("remote")] public long Remote { get; set; }
    [Column("at_field_duty")] public long AtFieldDuty { get; set; }
}
