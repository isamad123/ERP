using System.ComponentModel.DataAnnotations.Schema;

namespace Erp.Hrm.Infrastructure.Reports;

// The rows of the read-only HR reporting views of slice S1.51a (rules.yaml functions hrm.rpt_hr_*). Each class mirrors the columns of one view, by name; none has a pay
// or salary member (FR-HRM-GHR-06; a unit test reads the classes and the catalogue). The members marked NotMapped are added by the service after reading: the names of units,
// branches and locations (kernel records, never joined in the view: D-10) and the derived figures.

/// <summary>A row that sits in a unit, branch and location whose names the service adds.</summary>
internal interface IPlacedRow
{
    Guid? OrgUnitId { get; }

    Guid? BranchId { get; }

    Guid? LocationId { get; }

    string? UnitName { set; }

    string? BranchName { set; }

    string? LocationName { set; }
}

/// <summary>A row that names an employee: the names follow the field rules of <c>hrm.persons</c> in the row's company (R-533).</summary>
internal interface INamedRow
{
    Guid CompanyId { get; }

    /// <summary>The employment and its unit and branch: where the row's person is placed, so a name is judged by the roles whose scope covers the row (R-533 review H1).</summary>
    Guid EmploymentId { get; }

    Guid? OrgUnitId { get; }

    Guid? BranchId { get; }

    string FirstName { get; set; }

    string? LastName { get; set; }
}

internal sealed class EmployeeRow : IPlacedRow, INamedRow
{
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("person_id")] public Guid PersonId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("gender")] public string Gender { get; set; } = string.Empty;
    [Column("date_of_birth")] public DateOnly? DateOfBirth { get; set; }
    [Column("employee_type")] public string EmployeeType { get; set; } = string.Empty;
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("joining_date")] public DateOnly JoiningDate { get; set; }
    [Column("confirmation_date")] public DateOnly? ConfirmationDate { get; set; }
    [Column("expected_end_date")] public DateOnly? ExpectedEndDate { get; set; }
    [Column("separation_date")] public DateOnly? SeparationDate { get; set; }
    [Column("assigned_from")] public DateOnly? AssignedFrom { get; set; }
    [Column("assigned_to")] public DateOnly? AssignedTo { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("position_id")] public Guid? PositionId { get; set; }
    [Column("title")] public string? Title { get; set; }
    [Column("grade_id")] public Guid? GradeId { get; set; }
    [Column("grade_code")] public string? GradeCode { get; set; }
    [Column("grade_name")] public string? GradeName { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("manager_employment_id")] public Guid? ManagerEmploymentId { get; set; }

    [NotMapped] public string? UnitName { get; set; }
    [NotMapped] public string? BranchName { get; set; }
    [NotMapped] public string? LocationName { get; set; }
}

/// <summary>One group of the strength report (not a view row: the service counts the employee view by one dimension).</summary>
internal sealed class StrengthRow : IPlacedRow
{
    public string GroupBy { get; set; } = string.Empty;
    public Guid? GroupId { get; set; }
    public string? Code { get; set; }
    public string? Name { get; set; }
    public long Headcount { get; set; }
    public long Male { get; set; }
    public long Female { get; set; }
    public long Other { get; set; }

    // The group's id is its unit, branch or location; the service sets the one the report is grouped by, so the names come from the same lookup.
    Guid? IPlacedRow.OrgUnitId => GroupBy == "unit" ? GroupId : null;
    Guid? IPlacedRow.BranchId => GroupBy == "branch" ? GroupId : null;
    Guid? IPlacedRow.LocationId => GroupBy == "location" ? GroupId : null;
    string? IPlacedRow.UnitName { set => Name ??= value; }
    string? IPlacedRow.BranchName { set => Name ??= value; }
    string? IPlacedRow.LocationName { set => Name ??= value; }
}

internal sealed class MovementRow : IPlacedRow, INamedRow
{
    [Column("event_id")] public Guid EventId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("reason_code")] public string ReasonCode { get; set; } = string.Empty;
    [Column("effective_date")] public DateOnly EffectiveDate { get; set; }
    [Column("movement")] public string Movement { get; set; } = string.Empty;
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("grade_id")] public Guid? GradeId { get; set; }
    [Column("grade_code")] public string? GradeCode { get; set; }
    [Column("title")] public string? Title { get; set; }

    [NotMapped] public string? UnitName { get; set; }
    [NotMapped] public string? BranchName { get; set; }
    [NotMapped] public string? LocationName { get; set; }
}

internal sealed class CelebrationRow : IPlacedRow, INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("base_date")] public DateOnly BaseDate { get; set; }
    [Column("month_day")] public string MonthDay { get; set; } = string.Empty;

    /// <summary>The next day the birthday or anniversary falls on, from the first day of the window (set after reading; not a view column).</summary>
    [NotMapped] public DateOnly NextDate { get; set; }

    /// <summary>The age or the years of service reached on <see cref="NextDate"/>.</summary>
    [NotMapped] public int Years { get; set; }

    [NotMapped] public string? UnitName { get; set; }
    [NotMapped] public string? BranchName { get; set; }
    [NotMapped] public string? LocationName { get; set; }
}

internal sealed class DocumentExpiryRow : IPlacedRow, INamedRow
{
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("document_type")] public string DocumentType { get; set; } = string.Empty;
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("issue_date")] public DateOnly? IssueDate { get; set; }
    [Column("expiry_date")] public DateOnly ExpiryDate { get; set; }

    /// <summary>Whole days from the company's today to the expiry date; negative when it has passed (set after reading; not a view column).</summary>
    [NotMapped] public int DaysToExpiry { get; set; }

    [NotMapped] public string? UnitName { get; set; }
    [NotMapped] public string? BranchName { get; set; }
    [NotMapped] public string? LocationName { get; set; }
}

/// <summary>A contract end or the end of an open probation (view <c>hrm.rpt_hr_expiries</c>, S1.51b).</summary>
internal sealed class ExpiryRow : IPlacedRow, INamedRow
{
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("first_name")] public string FirstName { get; set; } = string.Empty;
    [Column("last_name")] public string? LastName { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("branch_id")] public Guid? BranchId { get; set; }
    [Column("location_id")] public Guid? LocationId { get; set; }
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("end_date")] public DateOnly EndDate { get; set; }

    /// <summary>Whole days from the company's today to the end date; negative when it has passed (set after reading; not a view column).</summary>
    [NotMapped] public int DaysToEnd { get; set; }

    [NotMapped] public string? UnitName { get; set; }
    [NotMapped] public string? BranchName { get; set; }
    [NotMapped] public string? LocationName { get; set; }
}
