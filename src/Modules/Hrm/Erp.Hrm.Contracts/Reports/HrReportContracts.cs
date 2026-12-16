namespace Erp.Hrm.Contracts.Reports;

/// <summary>
/// Permission of the standard HR reports (slice S1.51a, CR-106 S1.51a detail; FR-HRM-RPT-02, RPT-04). The permission opens the reports and the catalogue; which rows appear is the
/// data scope of the caller's read grant on the table behind each report (<c>hrm.employments</c>, <c>hrm.employment_events</c>, <c>hrm.employee_documents</c>), so a manager sees the
/// team and HR the company. No report has a pay or salary column; the personal field date of birth is shown only to a caller whose role may read it (GHR-06).
/// </summary>
public static class HrReportPermissions
{
    public const string Read = "hrm.reports.hr.read";

    /// <summary>Every code declared in permissions.json for the HR reports (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read];
}

/// <summary>The standard HR reports (FR-HRM-RPT-02): the code in the URL, and the code an export of the report carries.</summary>
public static class HrReportCodes
{
    public const string EmployeeMaster = "employee_master";
    public const string Strength = "strength";
    public const string Movements = "movements";
    public const string Celebrations = "celebrations";
    public const string DocumentExpiry = "document_expiry";
    public const string Expiries = "expiries";

    /// <summary>Every report this part builds. Leave, attendance and payroll reports keep their own codes, listed in the catalogue.</summary>
    public static IReadOnlyList<string> All { get; } = [EmployeeMaster, Strength, Movements, Celebrations, DocumentExpiry, Expiries];

    /// <summary>The export type of a report (the key the export centre and the export button use).</summary>
    public static string ExportType(string code) => "hrm.rpt_hr_" + code;
}

/// <summary>How a movement is grouped (the <c>kind</c> filter of the movements report) and what a celebration is (the <c>kind</c> filter of the celebrations report).</summary>
public static class HrReportKinds
{
    public const string Joiner = "joiner";
    public const string Transfer = "transfer";
    public const string Promotion = "promotion";
    public const string Exit = "exit";
    public const string Other = "other";

    /// <summary>The kinds of the contract and probation expiries report (S1.51b).</summary>
    public const string ContractEnd = "contract_end";
    public const string ProbationEnd = "probation_end";

    public const string Birthday = "birthday";
    public const string WorkAnniversary = "work_anniversary";

    /// <summary>The dimensions of the strength report.</summary>
    public const string ByUnit = "unit";
    public const string ByGrade = "grade";
    public const string ByLocation = "location";
    public const string ByBranch = "branch";
}

/// <summary>
/// Permission of the executive workspace (slice S1.69c, CR-170; FR-HRM-WSP-27 to -33, spec 06a section 28.2 "access executive dashboards"; R-1390). It opens the dashboard, the drill-downs, the
/// definitions and the executive map tile; which people every figure covers is the data scope of this permission's own resource <c>hrm.executive_dashboard</c>, so a role can see aggregates over
/// its scope without reading a single employee record. An individual level is reached only through the report behind the figure, with that report's own permission and scope.
/// </summary>
public static class ExecutivePermissions
{
    public const string Read = "hrm.executive_dashboard.read";

    /// <summary>The resource whose data scope bounds the figures (a region, a unit subtree, assigned units, a company or all).</summary>
    public const string Resource = "hrm.executive_dashboard";

    /// <summary>Every code declared in permissions.json for the executive workspace (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read];
}
