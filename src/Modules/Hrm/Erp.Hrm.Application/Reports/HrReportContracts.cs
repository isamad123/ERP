using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Reports;

/// <summary>The filters of a standard HR report. A filter a report has no use for is ignored.</summary>
public sealed class HrReportQuery
{
    public Guid? CompanyId { get; init; }

    /// <summary>The day the employee master and the strength report answer for (default: the company's today).</summary>
    public DateOnly? AsOf { get; init; }

    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    /// <summary>Birthdays and anniversaries, document expiry: how many days from today (default 30 and 60; at most 366).</summary>
    public int? Days { get; init; }

    public Guid? UnitId { get; init; }

    public Guid? BranchId { get; init; }

    public Guid? LocationId { get; init; }

    public Guid? GradeId { get; init; }

    public Guid? EmploymentId { get; init; }

    /// <summary>Employee number or name contains.</summary>
    public string? Search { get; init; }

    /// <summary>Employment status (employee master) or paper status (document expiry).</summary>
    public string? Status { get; init; }

    /// <summary>Employee type (employee master), movement group, celebration kind or document type.</summary>
    public string? Kind { get; init; }

    /// <summary>Strength report: unit, grade, location or branch (default unit).</summary>
    public string? GroupBy { get; init; }

    /// <summary>Employee master: <c>male</c>, <c>female</c> or another recorded value (S1.51b: the drill-down of the gender tile).</summary>
    public string? Gender { get; init; }

    /// <summary>Employee master: age in whole years on the as-of day, from (included). Needs the right to read the date of birth (S1.51b: the age tile's drill-down).</summary>
    public int? AgeFrom { get; init; }

    /// <summary>Employee master: age in whole years on the as-of day, to (included).</summary>
    public int? AgeTo { get; init; }
}

/// <summary>
/// The HR dashboard (slice S1.51b, FR-HRM-RPT-01): headcount by unit and grade, joiners and leavers by month, gender and age mix, attrition with its formula, leave liability in units, and
/// contract and probation expiries. Every number comes from the same scoped query as the list behind it, so a tile equals its drill-down; each tile names its drill-down (a report code and its filters).
/// </summary>
public interface IHrDashboardService
{
    Task<PeopleResult> DashboardAsync(HrReportQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// The standard HR reports (slice S1.51a Build items 1, 2 and 4, FR-HRM-RPT-02, RPT-04): employee master, strength by unit, grade, location or branch, movements,
/// birthdays and work anniversaries, and document expiry, each over a read-only database view in the HR schema with the data scope, the personal-field rule and the
/// names of units, branches and locations applied here. The export centre reads the same rows through <see cref="ReadRowsAsync"/> as the person who asked.
/// </summary>
public interface IHrReportService
{
    /// <summary>The catalogue of standard reports the caller may open: this module's, and the attendance, leave and payroll reports it lists.</summary>
    Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken);

    Task<PeopleResult> RunAsync(string code, HrReportQuery query, int? limit, int? offset, CancellationToken cancellationToken);

    /// <summary>One page of a report for the export engine: the rows as JSON objects, in the report's fixed order, and the offset of the next page; null when the caller may not run it.</summary>
    /// <see cref="ValueTuple{T1, T2, T3}.Item3"/>: the classed fields the page shows unmasked (names and the date of birth, R-533), for the export's access-log row.
    Task<(IReadOnlyList<System.Text.Json.Nodes.JsonObject> Rows, int? Next, IReadOnlyList<string> Shown)?> ReadRowsAsync(string code, HrReportQuery query, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>The column keys, JSON names and field class of a report (for the export engine); null for an unknown code.</summary>
    IReadOnlyList<(string Key, string JsonName, string? FieldClass)>? ColumnsOf(string code);

    /// <summary>Whether the caller may read the personal date-of-birth field in the company (all companies when null); the export engine hides that column when not.</summary>
    Task<bool> CanReadBirthDateAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>The caller's access to a field of <c>hrm.persons</c> in the company (all companies when null), by the roles' field rules: the export engine masks or hides name columns with it (R-533).</summary>
    Task<Erp.BuildingBlocks.Application.Security.FieldAccessLevel> PersonFieldAsync(Guid? companyId, string field, CancellationToken cancellationToken);

    /// <summary>The caller's access in the company to a column that shows a field of the person's job the customer gave a class (R-3197); null for every other column.</summary>
    Task<Erp.BuildingBlocks.Application.Security.FieldAccessLevel?> JobColumnAsync(Guid? companyId, string column, CancellationToken cancellationToken);
}
