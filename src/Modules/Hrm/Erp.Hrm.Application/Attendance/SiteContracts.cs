using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Attendance;

/// <summary>A site as written: create (company and location) and change of the details.</summary>
public sealed record SiteWrite(
    Guid? CompanyId,
    Guid? LocationId,
    string? Kind,
    bool? Temporary,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<Guid>? OwnerUserIds,
    string? Note,
    long? RowVersion);

/// <summary>A lifecycle step of a site: the day it takes effect (activation, deactivation), the reason (deactivation, archive) and the row version.</summary>
public sealed record SiteAction(DateOnly? From, string? Reason, long? RowVersion);

public sealed record SiteQuery(Guid? CompanyId, string? Status, string? Kind, int Page, int PageSize);

/// <summary>A point as written: latitude and longitude in decimal degrees.</summary>
public sealed record PointWrite(decimal? Latitude, decimal? Longitude);

/// <summary>A new version of one boundary of a site (FR-HRM-ATT-25, -30): which boundary (empty = a new one), the shape, from when, a label and where it came from.</summary>
public sealed record FenceWrite(
    int? FenceNo,
    string? Shape,
    PointWrite? Center,
    decimal? RadiusM,
    IReadOnlyList<PointWrite>? Vertices,
    DateOnly? ValidFrom,
    string? Label,
    string? Source);

/// <summary>A boundary to check without saving: the editor's live check of shape, limits and overlap with other sites' fences.</summary>
public sealed record FenceCheck(Guid? CompanyId, Guid? SiteId, string? Shape, PointWrite? Center, decimal? RadiusM, IReadOnlyList<PointWrite>? Vertices, DateOnly? AsOf);

/// <summary>A boundary file to read (GeoJSON text) for the editor's preview; nothing is saved.</summary>
public sealed record GeoFileRead(Guid? CompanyId, string? Text);

/// <summary>An action on a fence version: its row version.</summary>
public sealed record FenceAction(long? RowVersion);

/// <summary>Who a site applies to: a rule of the policy framework or one employment, primary or secondary, precedence and dates (FR-HRM-ATT-27).</summary>
public sealed record ApplicabilityWrite(string? Kind, JsonElement? Rule, Guid? EmploymentId, int? Precedence, DateOnly? ValidFrom, DateOnly? ValidTo);

/// <summary>Ending or removing an applicability row: the day after its last day (ending) and the row version.</summary>
public sealed record ApplicabilityAction(DateOnly? ValidTo, long? RowVersion);

/// <summary>A rule to try before it is saved: who in the company it would reach on a day.</summary>
public sealed record ApplicabilityPreview(Guid? CompanyId, JsonElement? Rule, DateOnly? AsOf);

/// <summary>
/// Attendance sites, their fences and applicability (slice S1.64a Build items 2, 3 and 5; FR-HRM-ATT-23 to -34). Every call checks its permission and the company scope;
/// a fence's boundary is shown only to holders of <c>hrm.geo_fences.read</c>.
/// </summary>
public interface ISiteService
{
    Task<PeopleResult> ListAsync(SiteQuery query, CancellationToken cancellationToken);

    /// <summary>A site with its location, every fence version (boundaries for fence readers), its applicability rows and the map settings.</summary>
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(SiteWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, SiteWrite write, CancellationToken cancellationToken);

    /// <summary>Activates a draft or inactive site from a day; a temporary site waits for approval while the setting says so.</summary>
    Task<PeopleResult> ActivateAsync(Guid id, SiteAction action, CancellationToken cancellationToken);

    Task<PeopleResult> DeactivateAsync(Guid id, SiteAction action, CancellationToken cancellationToken);

    Task<PeopleResult> ArchiveAsync(Guid id, SiteAction action, CancellationToken cancellationToken);

    /// <summary>Address search through the configured adapter; none ships, so the answer says it is not configured (finding 7).</summary>
    Task<PeopleResult> AddressSearchAsync(string? query, CancellationToken cancellationToken);
}

/// <summary>Fence versions (FR-HRM-ATT-25, -26, -30 to -32): add a version, withdraw one before its first day, check a boundary, read a boundary file.</summary>
public interface IFenceService
{
    Task<PeopleResult> AddAsync(Guid siteId, FenceWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid fenceId, FenceAction action, CancellationToken cancellationToken);

    Task<PeopleResult> CheckAsync(FenceCheck check, CancellationToken cancellationToken);

    Task<PeopleResult> ReadFileAsync(GeoFileRead read, CancellationToken cancellationToken);
}

/// <summary>Applicability (FR-HRM-ATT-27, -28): rows, the preview of a rule, the employees a site reaches and the sites of an employee on a day.</summary>
public interface ISiteApplicabilityService
{
    Task<PeopleResult> AddAsync(Guid siteId, ApplicabilityWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> EndAsync(Guid rowId, ApplicabilityAction action, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveAsync(Guid rowId, ApplicabilityAction action, CancellationToken cancellationToken);

    Task<PeopleResult> PreviewAsync(ApplicabilityPreview preview, CancellationToken cancellationToken);

    /// <summary>The employees whose primary or secondary site this is on the day (ATT-31 "previewing which employees the location applies to").</summary>
    Task<PeopleResult> EmployeesAsync(Guid siteId, DateOnly? asOf, CancellationToken cancellationToken);

    /// <summary>The sites of one employee on a day, with the reasons.</summary>
    Task<PeopleResult> SitesOfAsync(Guid employmentId, DateOnly? asOf, CancellationToken cancellationToken);
}

/// <summary>A boundary of a site in force on a day, decrypted.</summary>
public sealed record SiteFence(Guid FenceId, int FenceNo, int VersionNo, DateOnly ValidFrom, GeoShape Shape);

/// <summary>One site of a person on a day: how it reaches them (primary, secondary, roster), its state and the boundaries in force that day.</summary>
public sealed record EmployeeSite(Guid SiteId, Guid LocationId, string Kind, string Role, bool Temporary, DateTimeOffset? ExpiresAt, IReadOnlyList<SiteFence> Fences);

/// <summary>The sites of one person on one day.</summary>
public sealed record EmployeeSites(Guid EmploymentId, DateOnly Day, IReadOnlyList<EmployeeSite> Sites);

/// <summary>
/// The sites a person may record attendance at on a day (slice S1.64a Build item 3), for the capture validator of part b and field duty (S1.67). Reads under no
/// permission of the caller: the caller decides what it may show. The fences are the versions in force on the day, so a later change never alters a past answer.
/// </summary>
public interface IAttendanceSites
{
    Task<EmployeeSites?> SitesOfAsync(Guid employmentId, DateOnly day, DateTimeOffset at, CancellationToken cancellationToken);
}
