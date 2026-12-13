namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions and names of the parallel-run tool (slice S1.62a, CR-134; FR-HRM-PAY-35, FR-XM-32). The generated reads of the four tables stay (<c>hrm.parallel_runs.read</c> is the
/// generated read's code); their generated writes are closed: the parallel-run service imports, compares, reviews and signs off. Amounts are salary-class data: a caller also needs the
/// field class (GHR-06).
/// </summary>
public static class ParallelPermissions
{
    /// <summary>Read comparisons, differences and reports (rows by the data scope, amounts by the salary class). The generated endpoints of the four tables are excluded (the tool serves its own reads), so the codes are declared by hand.</summary>
    public const string Read = "hrm.parallel_runs.read";

    /// <summary>Read the legacy lines, the differences and the mappings (the data scope of each table is named by its own read code).</summary>
    public const string LinesRead = "hrm.parallel_run_lines.read";

    public const string DifferencesRead = "hrm.parallel_run_differences.read";

    public const string MappingsRead = "hrm.parallel_run_mappings.read";

    /// <summary>Make a comparison, import the legacy file, set the tolerance, work the comparison out, review and accept differences, keep the mappings.</summary>
    public const string Manage = "hrm.parallel_runs.manage";

    /// <summary>Sign off a comparison (never the person who imported, compared or accepted a difference of it: FR-XM-32).</summary>
    public const string Signoff = "hrm.parallel_runs.signoff";

    public static IReadOnlyList<string> HandWritten { get; } = [Read, LinesRead, DifferencesRead, MappingsRead, Manage, Signoff];
}

/// <summary>Names the parallel-run tool uses outside the service: the approval document type, the file owner type, the export type and the readiness item.</summary>
public static class ParallelNames
{
    /// <summary>Document type of the sign-off approval (<c>workflow.json</c>).</summary>
    public const string SignoffDocumentType = "hrm.parallel_run_signoff";

    /// <summary>Owner type of the retained legacy file (the table name).</summary>
    public const string OwnerType = "hrm.parallel_runs";

    /// <summary>Export type of the differences list (the CSV and Excel files of the report).</summary>
    public const string DifferencesExportType = "hrm.rpt_parallel_differences";

    /// <summary>Code of the readiness item (<c>pay-readiness.json</c>).</summary>
    public const string ReadinessItem = "parallel_run_reviewed";
}
