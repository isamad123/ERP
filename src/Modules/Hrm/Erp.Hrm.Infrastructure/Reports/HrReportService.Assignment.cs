using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// The columns of a report that come from a person's job (<c>hrm.employment_assignments</c>): title, grade, position, manager and place (R-3197; FR-ADM-SEC-05). The product gives none of them a class, so the
/// report's own right decides, as before. From the moment a customer classes one, the report asks that table's field rules for it, row by row, as every list does: hidden is left empty, masked is masked, and a
/// filter or a grouping by it counts only the rows where the caller may read it.
/// </summary>
internal sealed partial class HrReportService
{
    /// <summary>The field of the job and the report columns that show it.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> JobColumns = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["title"] = ["title"],
        ["grade_id"] = ["grade_id", "grade_code", "grade_name"],
        ["position_id"] = ["position_id"],
        ["manager_employment_id"] = ["manager_employment_id"],
        ["org_unit_id"] = ["org_unit_id", "unit_name"],
        ["branch_id"] = ["branch_id", "branch_name"],
        ["location_id"] = ["location_id", "location_name"],
    };

    private readonly SortedSet<string> _jobShown = new(StringComparer.Ordinal);

    /// <summary>The class a customer gave the field of the job, or null.</summary>
    private static string? JobClass(string field) => EmploymentAssignmentAccess.Fields.Find(field)?.FieldClass;

    private static string? JobFieldOf(string column) => JobColumns.Where(j => j.Value.Contains(column, StringComparer.Ordinal)).Select(j => j.Key).FirstOrDefault();

    internal static string ColumnOf(PropertyInfo p) => p.GetCustomAttribute<ColumnAttribute>()?.Name ?? ToSnake(p.Name);

    /// <summary>The caller's access to a report column that shows a classed field of the job; null for every other column. The upper bound of the answers row by row, for the export's list of columns.</summary>
    public async Task<FieldAccessLevel?> JobColumnAsync(Guid? companyId, string column, CancellationToken cancellationToken) =>
        JobFieldOf(column) is { } field && JobClass(field) is not null
            ? (await fields.ForAsync(EmploymentAssignmentAccess.Fields, "read", companyId, cancellationToken).ConfigureAwait(false)).Of(field)
            : null;

    /// <summary>The rows whose job field the caller reaches at <paramref name="level"/>; a row no role covers never does.</summary>
    private async Task<Expression<Func<T, bool>>> JobFieldWhereAsync<T>(string field, FieldAccessLevel level, CancellationToken ct)
        where T : class, INamedRow =>
        (await fields.PlanAsync(EmploymentAssignmentAccess.Fields, Target<T>(EmploymentAssignmentAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct)
            .ConfigureAwait(false)).RowsWhere(field, level, coveredOnly: true);

    /// <summary>Null while the grade has no class: then a filter or a grouping by grade counts every row, as before.</summary>
    private async Task<Expression<Func<EmployeeRow, bool>>?> GradeReadableAsync(CancellationToken ct) =>
        JobClass("grade_id") is null ? null : await JobFieldWhereAsync<EmployeeRow>("grade_id", FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false);

    /// <summary>Applies the field rules of the classed job fields to a page. Last of the steps, because the unit and the branch of a row also place it for the other rules.</summary>
    private async Task ShapeJobAsync<T>(IReadOnlyCollection<T> rows, CancellationToken ct)
        where T : class, INamedRow
    {
        if (rows.Count == 0)
        {
            return;
        }

        var levels = new List<(string Field, List<PropertyInfo> Shown, Func<T, bool> Read, Func<T, bool> Masked)>();
        foreach (var (field, columns) in JobColumns)
        {
            if (JobClass(field) is not null && typeof(T).GetProperties().Where(p => columns.Contains(ColumnOf(p), StringComparer.Ordinal)).ToList() is { Count: > 0 } shown)
            {
                levels.Add((field, shown, (await JobFieldWhereAsync<T>(field, FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false)).Compile(),
                    (await JobFieldWhereAsync<T>(field, FieldAccessLevel.Masked, ct).ConfigureAwait(false)).Compile()));
            }
        }

        foreach (var r in rows)
        {
            // Judged first, for all fields: leaving one out must not change where the row lies for the next.
            foreach (var (field, shown, access) in levels.Select(l => (l.Field, l.Shown, l.Read(r) ? FieldAccessLevel.ReadOnly : l.Masked(r) ? FieldAccessLevel.Masked : FieldAccessLevel.Hidden)).ToList())
            {
                foreach (var p in shown)
                {
                    if (access.Shows())
                    {
                        if (p.GetValue(r) is not null) { _jobShown.Add(field); }
                    }
                    else
                    {
                        p.SetValue(r, access == FieldAccessLevel.Masked && p.GetValue(r) is string text ? FieldShaping.Mask(JsonValue.Create(text))!.GetValue<string>() : null);
                    }
                }
            }
        }
    }
}
