namespace Erp.Hrm.Contracts.Attendance;

/// <summary>
/// The permissions of attendance sites and geo-fences (slice S1.64a Build items 2 to 5; FR-HRM-ATT-29, -33; spec 06a section 28.2). Reads of sites, fences and
/// applicability are the generated read permissions of their tables; managing fences is a permission of its own, distinct from reading sites (ATT-33).
/// </summary>
public static class SitePermissions
{
    public const string SitesRead = "hrm.attendance_sites.read";
    public const string SitesManage = "hrm.attendance_sites.manage";
    public const string SitesTemporary = "hrm.attendance_sites.temporary";
    public const string FencesRead = "hrm.geo_fences.read";
    public const string FencesManage = "hrm.geo_fences.manage";
    public const string ApplicabilityRead = "hrm.site_applicability.read";
    public const string ApplicabilityManage = "hrm.site_applicability.manage";

    /// <summary>The hand-written codes of the HR permission manifest (the three reads are generated).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [SitesManage, SitesTemporary, FencesManage, ApplicabilityManage];
}

/// <summary>Codes attendance sites share with the kernel and the web (slice S1.64a).</summary>
public static class SiteNames
{
    public const string TemporarySiteDocumentType = "hrm.temporary_site";
    public const string ExpiryJob = "hrm.site_expiry";
    public const string SitesImport = "hrm.sites";
    public const string ApplicabilityImport = "hrm.site_applicability";
    public const string ExportType = "hrm.attendance_sites_geo";
    public const string GeometryPurpose = "hrm.geo_fences.geometry";
}
