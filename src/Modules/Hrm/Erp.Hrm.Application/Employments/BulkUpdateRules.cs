using System.Globalization;

namespace Erp.Hrm.Application.Employments;

/// <summary>The value kinds of the fields a bulk update may change.</summary>
public enum BulkValueKind
{
    Id,
    Text,
    Number,
}

/// <summary>
/// One field a bulk update may change: its stored code, its name in requests, its kind, whether it may be emptied and its longest text. <paramref name="RestoresEmpty"/>: a request never empties it, but an
/// approved rollback puts "none" back where there was none (the pay group, S1.87b, R-2592).
/// </summary>
public sealed record BulkField(string Code, string Name, BulkValueKind Kind, bool Clearable, int MaxLength = 0, bool RestoresEmpty = false);

/// <summary>The assignment values of one person on one day that bulk updates read and compare (the fields of <see cref="BulkUpdateRules.Fields"/>).</summary>
public sealed record AssignmentValues(Guid OrgUnitId, Guid BranchId, Guid? LocationId, Guid? PositionId, Guid? GradeId, string Title, Guid? ManagerEmploymentId, string? WorkSchedule, decimal Fte, Guid? PayGroupId);

/// <summary>Who a bulk update is for (R-955): an explicit list, or a filter over the company's current employees.</summary>
public sealed class BulkSelection
{
    /// <summary><c>list</c> or <c>filter</c>.</summary>
    public string? Mode { get; init; }

    public IReadOnlyList<Guid>? Ids { get; init; }

    public BulkFilter? Filter { get; init; }
}

/// <summary>The filter of a selection by the assignment in force on the effective date (of whoever joins later: on the joining day, R-2633); every part given must match.</summary>
public sealed class BulkFilter
{
    public Guid? OrgUnitId { get; init; }

    public Guid? BranchId { get; init; }

    public Guid? LocationId { get; init; }

    public Guid? PositionId { get; init; }

    public Guid? GradeId { get; init; }

    public Guid? ManagerEmploymentId { get; init; }

    public string? EmployeeType { get; init; }

    /// <summary>S1.87b (R-2591): only people without a pay group on the effective date, or on the joining day of whoever joins later (listed as blocked, never left out silently).</summary>
    public bool? WithoutPayGroup { get; init; }
}

/// <summary>
/// Pure rules of bulk updates (slice S1.73a instalment 2; FR-HRM-EMP-12, R-955): which fields a bulk update may change (the assignment and job fields the employment event catalogue
/// allows, and since S1.87b the pay group (R-2590); never an amount, statutory or personal fields), how a value is read and compared, and what each person of a batch is planned as. Nothing is combined or recalculated here:
/// every change is an employment event written by the employment service.
/// </summary>
public static class BulkUpdateRules
{
    /// <summary>A batch never exceeds this many people (R-955).</summary>
    public const int MaxRows = 5000;

    public const string StatusDraft = "draft";
    public const string StatusPending = "pending_approval";
    public const string StatusApproved = "approved";
    public const string StatusApplying = "applying";
    public const string StatusApplied = "applied";
    public const string StatusRollbackPending = "rollback_pending";
    public const string StatusRollbackApproved = "rollback_approved";
    public const string StatusRollingBack = "rolling_back";
    public const string StatusRolledBack = "rolled_back";
    public const string StatusRejected = "rejected";
    public const string StatusCancelled = "cancelled";

    public const string Planned = "planned";
    public const string Unchanged = "unchanged";
    public const string Blocked = "blocked";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string RolledBack = "rolled_back";
    public const string ChangedSince = "changed_since";
    public const string RollbackFailed = "rollback_failed";

    /// <summary>The stored code of the pay group field (S1.87b).</summary>
    public const string PayGroupCode = "pay_group_id";

    public const string DocumentType = "hrm.bulk_update";

    /// <summary>The approval of a rollback (review S1.73a M2, R-1351): a rollback waits for a second person like the batch itself.</summary>
    public const string RollbackDocumentType = "hrm.bulk_update_rollback";

    public const string UnknownField = "errors.hrm.bulk.unknown_field";
    public const string ValueRequired = "errors.hrm.bulk.value_required";
    public const string BadValue = "errors.hrm.bulk.bad_value";
    public const string NotClearable = "errors.hrm.bulk.not_clearable";
    public const string BadKind = "errors.hrm.bulk.bad_kind";
    public const string RollbackWaiting = "errors.hrm.bulk.rollback_waiting";

    /// <summary>A way back is run from the day that was approved, never from another one sent with the call (S1.92, R-2635).</summary>
    public const string RollbackDayFixed = "errors.hrm.bulk.rollback_day_fixed";
    public const string TooMany = "errors.hrm.bulk.too_many";
    public const string NoneSelected = "errors.hrm.bulk.none_selected";
    public const string BadSelection = "errors.hrm.bulk.bad_selection";
    public const string NotDraft = "errors.hrm.bulk.not_draft";
    public const string NothingToApply = "errors.hrm.bulk.nothing_to_apply";
    public const string NotApproved = "errors.hrm.bulk.not_approved";
    public const string NotApplied = "errors.hrm.bulk.not_applied";
    public const string ItemNotCurrent = "errors.hrm.bulk.item_not_current";
    public const string ItemBeforeJoining = "errors.hrm.bulk.item_before_joining";
    public const string ItemNoAssignment = "errors.hrm.bulk.item_no_assignment";
    public const string ItemWaitingApproval = "errors.hrm.bulk.item_waiting_approval";
    public const string ChangedSinceMessage = "errors.hrm.bulk.changed_since";
    public const string ChangedSinceDraft = "errors.hrm.bulk.changed_since_draft";
    public const string NoOldValue = "errors.hrm.bulk.no_old_value";
    public const string PayGroupNotFound = "errors.hrm.pay.group_not_found";
    public const string RollbackBeforeEffective = "errors.hrm.bulk.rollback_before_effective";

    /// <summary>
    /// The event kinds a bulk update may record each change as. A kind listed in <c>hrm.employment_events.approval_kinds</c> is allowed: the batch's approval by a second person who
    /// saw each person's change in the preview counts as each person's approval (review S1.73a M1, product owner ruling 2026-12-15, R-1350; FR-XM-32 holds through the batch).
    /// </summary>
    public static IReadOnlyList<string> Kinds { get; } = ["promotion", "demotion", "transfer", "grade_change"];

    /// <summary>The fields (assignment and job fields only; the cost allocation, acting flag and every employment, salary and personal field are not here).</summary>
    public static IReadOnlyList<BulkField> Fields { get; } =
    [
        new("org_unit_id", "orgUnitId", BulkValueKind.Id, false),
        new("branch_id", "branchId", BulkValueKind.Id, false),
        new("location_id", "locationId", BulkValueKind.Id, true),
        new("position_id", "positionId", BulkValueKind.Id, true),
        new("grade_id", "gradeId", BulkValueKind.Id, true),
        new("title", "title", BulkValueKind.Text, false, 200),
        new("manager_employment_id", "managerEmploymentId", BulkValueKind.Id, true),
        new("work_schedule", "workSchedule", BulkValueKind.Text, true, 100),
        new("fte", "fte", BulkValueKind.Number, false),
        new(PayGroupCode, "payGroupId", BulkValueKind.Id, false, RestoresEmpty: true),
    ];

    public static BulkField? FieldOf(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal) || string.Equals(f.Code, name, StringComparison.Ordinal));

    public static bool IsKind(string? kind) => kind is not null && Kinds.Contains(kind, StringComparer.Ordinal);

    /// <summary>The value as stored text, or the refusal key. An id is a lower-case guid, a decimal is invariant text greater than 0 and at most 1 (a full-time equivalent).</summary>
    public static (string? Text, string? Error) Parse(BulkField field, string? text)
    {
        ArgumentNullException.ThrowIfNull(field);
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t))
        {
            return (null, ValueRequired);
        }

        switch (field.Kind)
        {
            case BulkValueKind.Id:
                return Guid.TryParse(t, out var id) && id != Guid.Empty ? (id.ToString("D"), null) : (null, BadValue);
            case BulkValueKind.Number:
                return decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0m && d <= 1m ? (d.ToString("0.####", CultureInfo.InvariantCulture), null) : (null, BadValue);
            default:
                return t.Length > field.MaxLength ? (null, BadValue) : (t, null);
        }
    }

    /// <summary>The field's value in an assignment, as stored text (null when empty).</summary>
    public static string? ValueOf(BulkField field, AssignmentValues a)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(a);
        return field.Code switch
        {
            "org_unit_id" => a.OrgUnitId.ToString("D"),
            "branch_id" => a.BranchId.ToString("D"),
            "location_id" => a.LocationId?.ToString("D"),
            "position_id" => a.PositionId?.ToString("D"),
            "grade_id" => a.GradeId?.ToString("D"),
            "title" => a.Title,
            "manager_employment_id" => a.ManagerEmploymentId?.ToString("D"),
            "work_schedule" => string.IsNullOrEmpty(a.WorkSchedule) ? null : a.WorkSchedule,
            "fte" => a.Fte.ToString("0.####", CultureInfo.InvariantCulture),
            PayGroupCode => a.PayGroupId?.ToString("D"),
            _ => null,
        };
    }

    /// <summary>Whether two stored values are the same (ids in any case; null and empty are the same).</summary>
    public static bool Same(string? a, string? b) => string.Equals(string.IsNullOrEmpty(a) ? null : a, string.IsNullOrEmpty(b) ? null : b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What one person of a batch is planned as on the effective date: <see cref="Blocked"/> with the reason key when the employment is not current, joined later, or has no
    /// assignment that day; <see cref="Unchanged"/> when it already has the value; otherwise <see cref="Planned"/>.
    /// </summary>
    public static (string Outcome, string? Message) Classify(bool current, DateOnly joiningDate, DateOnly effectiveDate, bool hasAssignment, string? oldValue, string? newValue)
    {
        if (!current)
        {
            return (Blocked, ItemNotCurrent);
        }

        if (joiningDate > effectiveDate)
        {
            return (Blocked, ItemBeforeJoining);
        }

        if (!hasAssignment)
        {
            return (Blocked, ItemNoAssignment);
        }

        return Same(oldValue, newValue) ? (Unchanged, null) : (Planned, null);
    }

    /// <summary>The assignment part of an employment event that sets (or clears) the field.</summary>
    public static AssignmentInput Assignment(BulkField field, string? value, bool clear)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (clear)
        {
            return new AssignmentInput { Clear = [field.Name] };
        }

        return field.Code switch
        {
            "org_unit_id" => new AssignmentInput { OrgUnitId = Guid.Parse(value!) },
            "branch_id" => new AssignmentInput { BranchId = Guid.Parse(value!) },
            "location_id" => new AssignmentInput { LocationId = Guid.Parse(value!) },
            "position_id" => new AssignmentInput { PositionId = Guid.Parse(value!) },
            "grade_id" => new AssignmentInput { GradeId = Guid.Parse(value!) },
            "title" => new AssignmentInput { Title = value },
            "manager_employment_id" => new AssignmentInput { ManagerEmploymentId = Guid.Parse(value!) },
            "work_schedule" => new AssignmentInput { WorkSchedule = value },
            PayGroupCode => new AssignmentInput { PayGroupId = Guid.Parse(value!) },
            "fte" => new AssignmentInput { Fte = decimal.Parse(value!, CultureInfo.InvariantCulture) },
            _ => new AssignmentInput(),
        };
    }

    /// <summary>
    /// The value a rollback puts back (review S1.73a M2): the value the change replaced when it was applied, or, for an item applied before that value was recorded, the value seen
    /// when the batch was drafted.
    /// </summary>
    public static string? RestoreValue(DateTimeOffset? replacedAt, string? replacedValue, string? oldValue) => replacedAt is null ? oldValue : replacedValue;

    /// <summary>
    /// The assignment part of the corrective event that puts the old value back: the old value, or a clear when the person had none (an optional field), or null when a required
    /// field has no old value to go back to.
    /// </summary>
    public static AssignmentInput? Restore(BulkField field, string? oldValue) =>
        string.IsNullOrEmpty(oldValue) ? (field.Clearable || field.RestoresEmpty ? Assignment(field, null, clear: true) : null) : Assignment(field, oldValue, clear: false);

    /// <summary>Whether a person matches the filter by the assignment in force and the employee type.</summary>
    public static bool Matches(BulkFilter filter, AssignmentValues a, string employeeType)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(a);
        return (filter.OrgUnitId is null || filter.OrgUnitId == a.OrgUnitId)
            && (filter.BranchId is null || filter.BranchId == a.BranchId)
            && (filter.LocationId is null || filter.LocationId == a.LocationId)
            && (filter.PositionId is null || filter.PositionId == a.PositionId)
            && (filter.GradeId is null || filter.GradeId == a.GradeId)
            && (filter.ManagerEmploymentId is null || filter.ManagerEmploymentId == a.ManagerEmploymentId)
            && (filter.WithoutPayGroup != true || a.PayGroupId is null)
            && (string.IsNullOrEmpty(filter.EmployeeType) || string.Equals(filter.EmployeeType, employeeType, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a filter names at least one part (an empty filter would mean everyone, which a batch must say in a list, not by accident).</summary>
    public static bool IsEmpty(BulkFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return filter.OrgUnitId is null && filter.BranchId is null && filter.LocationId is null && filter.PositionId is null && filter.GradeId is null && filter.ManagerEmploymentId is null && filter.WithoutPayGroup != true
            && string.IsNullOrEmpty(filter.EmployeeType);
    }
}
