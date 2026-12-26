namespace Erp.Kernel.Application.Itg;

/// <summary>
/// What a list may send out by itself, through a file exchange (slice S1.74d4; review M4, R-2573): what <see cref="PortableExportRules"/> keeps inside the product, a second person's approval included, never leaves
/// unattended either. Nobody looks at such a file before it goes, so there is no exception by right: a list of which some rows are kept in, or whose rows depend on a further right, stays in whole.
/// </summary>
public static class OutgoingListRules
{
    /// <summary>Lists a module builds itself that show positions of people or of guarded places.</summary>
    private static readonly HashSet<string> Positions = new(StringComparer.Ordinal) { "hrm.location_points", "hrm.attendance_sites_geo", "hrm.trail_day" };

    /// <summary>Tables whose rows the portable export filters by a further right of the requester (salary letters, papers of a restricted type), which an ordinary list export does not ask.</summary>
    private static readonly HashSet<string> ByFurtherRight = new(StringComparer.Ordinal) { "hrm.employee_letters", "hrm.employee_documents" };

    /// <summary>
    /// Why the whole list stays in, or null. <paramref name="isTable"/>: the list shows a table, so a table nobody has decided about stays in too (fail closed); a report has no entry there and is its module's own
    /// decision.
    /// </summary>
    public static string? ListKeptIn(string code, bool isTable)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (Positions.Contains(code))
        {
            return PortableExportRules.Location;
        }

        if (!PortableExportRules.Schemas.Contains(code.Split('.')[0]))
        {
            return PortableExportRules.Machinery; // the audit log and the jobs are in no copy
        }

        var omitted = PortableExportRules.TableOmitted(code);
        if (omitted is not null && (isTable || omitted != PortableExportRules.Unreviewed))
        {
            return omitted;
        }

        // A table whose amounts follow the salary rules of another resource (early salary, R-2620) depends on a further right as well.
        return PortableExportRules.RowFilter(code)?.Reason ?? (ByFurtherRight.Contains(code) || PortableExportRules.SalaryAlsoOf(code) is not null ? PortableExportRules.Confidential : null);
    }

    /// <summary>Whether one column stays in: a secret, a position, a copied value, or a value that needs a right beside the list's own.</summary>
    public static bool ColumnKeptIn(string code, string column) =>
        PortableExportRules.ColumnOmitted(code, column) is not null || PortableExportRules.FurtherPermissions($"{code}.{column}") is not null || PortableExportRules.RevealPermission($"{code}.{column}") is not null;
}
