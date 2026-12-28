using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// The export of sites with their boundaries (slice S1.64a Build item 5; FR-HRM-ATT-34; export type <c>hrm.attendance_sites_geo</c>): one row per fence version that was not
/// withdrawn, with the site's location code, kind, status and dates and the boundary as a GeoJSON feature, the shape the boundary import reads back. The caller needs to
/// read fences (<c>hrm.geo_fences.read</c>) and sees the companies of that grant's scope. Filters: <c>companyId</c>, <c>status</c>.
/// </summary>
internal sealed class SiteExportReader(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldEncryptorProvider keys, IGeoService geo, IOrgStructure org) : IExportRowReader
{
    public string Code => SiteNames.ExportType;

    public string ReadPermission => SitePermissions.FencesRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>(
        [
            (new ExportColumn("location_code", "locationCode", null, false), "visible"),
            (new ExportColumn("kind", "kind", null, false), "visible"),
            (new ExportColumn("status", "status", null, false), "visible"),
            (new ExportColumn("effective_from", "effectiveFrom", null, false), "visible"),
            (new ExportColumn("effective_to", "effectiveTo", null, false), "visible"),
            (new ExportColumn("fence_no", "fenceNo", null, false), "visible"),
            (new ExportColumn("version_no", "versionNo", null, false), "visible"),
            (new ExportColumn("valid_from", "validFrom", null, false), "visible"),
            (new ExportColumn("valid_to", "validTo", null, false), "visible"),
            (new ExportColumn("shape", "shape", null, false), "visible"),
            (new ExportColumn("radius_m", "radiusM", null, false), "visible"),
            (new ExportColumn("geojson", "geojson", null, false), "visible"),
        ]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var empty = new ExportPage(new List<JsonObject>(), null, []);
        if (!await permissions.HasPermissionAsync(SitePermissions.FencesRead, cancellationToken).ConfigureAwait(false))
        {
            return empty;
        }

        var fences = await scope.ApplyAsync(db.Set<GeoFence>().AsNoTracking().Where(f => f.WithdrawnAt == null), GeoFenceAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var rows = from f in fences join s in db.Set<AttendanceSite>().AsNoTracking() on f.SiteId equals s.Id select new { Fence = f, Site = s };
        if (Filter(query.Filter, "companyId") is { } c && Guid.TryParse(c, out var company))
        {
            rows = rows.Where(r => r.Site.CompanyId == company);
        }

        if (Filter(query.Filter, "status") is { } status)
        {
            rows = rows.Where(r => r.Site.Status == status);
        }

        if (Guid.TryParse(after, out var cursor))
        {
            rows = rows.Where(r => r.Fence.Id.CompareTo(cursor) > 0);
        }

        var page = await rows.OrderBy(r => r.Fence.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        var locations = page.Count == 0 ? [] : (await org.FindAsync(OrgRecordKind.Location, [.. page.Select(p => p.Site.LocationId).Distinct()], cancellationToken).ConfigureAwait(false)).ToDictionary(l => l.Id);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var list = page.Select(r =>
        {
            var shape = FenceGeometry.Open(r.Fence, enc);
            return new JsonObject
            {
                ["locationCode"] = locations.GetValueOrDefault(r.Site.LocationId)?.Code,
                ["kind"] = r.Site.Kind,
                ["status"] = r.Site.Status,
                ["effectiveFrom"] = Day(r.Site.EffectiveFrom),
                ["effectiveTo"] = Day(r.Site.EffectiveTo),
                ["fenceNo"] = r.Fence.FenceNo,
                ["versionNo"] = r.Fence.VersionNo,
                ["validFrom"] = Day(r.Fence.ValidFrom),
                ["validTo"] = Day(r.Fence.ValidTo),
                ["shape"] = r.Fence.Shape,
                ["radiusM"] = r.Fence.RadiusM,
                ["geojson"] = geo.ToGeoJson(shape, r.Fence.Label),
            };
        }).ToList();
        return new ExportPage(list, page.Count == limit ? page[^1].Fence.Id.ToString() : null, []);
    }

    private static string? Day(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Filter(JsonElement filter, string name) =>
        filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
