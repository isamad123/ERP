namespace Erp.Hrm.Contracts.Reports;

/// <summary>
/// Permission of the mobile administrator reports (slice S1.69d item 19, CR-181; FR-HRM-RPT-07, spec 06a section 13A.3): devices, application usage, sign-in trends, offline synchronisation,
/// failed synchronisation events and notification delivery. Every report is an aggregate (counts by platform, version, state, day, function or event); none names a person, an address or a token
/// (R-1572). The kernel's tables are read through the kernel contract, never by the HR module.
/// </summary>
public static class MobileReportPermissions
{
    public const string Read = "hrm.reports.mobile.read";

    /// <summary>The resource of the endpoint's isolation probe.</summary>
    public const string Resource = "hrm.mobile_reports";

    public const string ExportPrefix = "hrm.rpt_mob_";

    public static string ExportType(string code) => ExportPrefix + code;

    /// <summary>Every code declared in permissions.json for the mobile reports (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read];
}
