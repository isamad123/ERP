using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Geo;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// The sealed boundary of a fence (slice S1.64 finding 5): a circle's centre or a polygon's vertices as compact JSON, encrypted with the customer's data key under the purpose
/// <c>hrm.geo_fences.geometry</c>; the radius is a plain column (not a place). Coordinates never leave the server in clear except in the answer to a fence reader, and never in a log.
/// </summary>
internal static class FenceGeometry
{
    public static byte[] Seal(GeoShape shape, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(enc);
        var json = new JsonObject();
        if (shape.Kind == GeoShapeKinds.Circle)
        {
            json["c"] = new JsonArray(shape.Center!.Latitude, shape.Center.Longitude);
        }
        else
        {
            json["v"] = new JsonArray([.. shape.Vertices.Select(p => (JsonNode)new JsonArray(p.Latitude, p.Longitude))]);
        }

        return enc.Encrypt(Encoding.UTF8.GetBytes(json.ToJsonString()), SiteNames.GeometryPurpose);
    }

    public static GeoShape Open(GeoFence row, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(enc);
        using var doc = JsonDocument.Parse(enc.Decrypt(row.Geometry, SiteNames.GeometryPurpose));
        var root = doc.RootElement;
        if (row.Shape == GeoShapeKinds.Circle)
        {
            var c = root.GetProperty("c");
            return GeoShape.Circle(new GeoPoint(c[0].GetDecimal(), c[1].GetDecimal()), row.RadiusM!.Value);
        }

        return GeoShape.Polygon([.. root.GetProperty("v").EnumerateArray().Select(p => new GeoPoint(p[0].GetDecimal(), p[1].GetDecimal()))]);
    }

    /// <summary>A shape as the API answers it.</summary>
    public static object Body(GeoShape shape) => shape.Kind == GeoShapeKinds.Circle
        ? new { shape = shape.Kind, center = (object?)Point(shape.Center!), radiusM = shape.RadiusM, vertices = Array.Empty<object>() }
        : new { shape = shape.Kind, center = (object?)null, radiusM = (decimal?)null, vertices = shape.Vertices.Select(Point).ToArray() };

    public static object Point(GeoPoint p) => new { latitude = p.Latitude, longitude = p.Longitude };

    /// <summary>The shape a request describes, coordinates rounded to six places and the radius to the centimetre; null with the field errors when it is incomplete.</summary>
    public static (GeoShape? Shape, Dictionary<string, string[]>? Errors) FromWrite(string? shape, PointWrite? center, decimal? radius, IReadOnlyList<PointWrite>? vertices)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        switch (shape)
        {
            case GeoShapeKinds.Circle:
                if (center?.Latitude is not { } lat || center.Longitude is not { } lon)
                {
                    errors["center"] = [SiteErrors.Required];
                }

                if (radius is null)
                {
                    errors["radiusM"] = [SiteErrors.Required];
                }

                return errors.Count > 0 ? (null, errors) : (GeoShape.Circle(new GeoPoint(Six(center!.Latitude!.Value), Six(center.Longitude!.Value)), Math.Round(radius!.Value, 2, MidpointRounding.AwayFromZero)), null);
            case GeoShapeKinds.Polygon:
                if (vertices is null || vertices.Any(v => v?.Latitude is null || v.Longitude is null))
                {
                    errors["vertices"] = [SiteErrors.Required];
                    return (null, errors);
                }

                var ring = vertices.Select(v => new GeoPoint(Six(v.Latitude!.Value), Six(v.Longitude!.Value))).ToList();
                if (ring.Count > 1 && ring[0] == ring[^1])
                {
                    ring.RemoveAt(ring.Count - 1); // a repeated closing vertex is the same ring
                }

                return (GeoShape.Polygon(ring), null);
            default:
                errors["shape"] = [shape is null ? SiteErrors.Required : GeoKeys.Kind];
                return (null, errors);
        }
    }

    private static decimal Six(decimal value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);
}

/// <summary>The kernel's geometry error keys as the HR services answer them.</summary>
internal static class GeoKeys
{
    public const string Kind = "errors.geo.kind";
}

/// <summary>Error keys and helpers shared by the site services.</summary>
internal static class SiteErrors
{
    public const string Required = PersonService.Required;
    public const string TooLong = PersonService.TooLong;
    public const string RowVersionRequired = PersonService.RowVersionRequired;
    public const string Concurrency = PersonService.Concurrency;
    public const string NotInCompany = "errors.hrm.site.not_in_company";
}

internal static class SiteSupport
{
    public const int TextLength = 2000;

    public static (int Page, int Size) Paging(int page, int size) => (Math.Max(1, page), Math.Clamp(size, 1, 200));

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Web);

    /// <summary>The geometry limits of a company: the radius settings, 0 meaning not set.</summary>
    public static GeoLimits Limits(int min, int max) => new(min > 0 ? min : null, max > 0 ? max : null);

    /// <summary>The kernel's problems as field errors of a request (paths as the kernel names them).</summary>
    public static Dictionary<string, string[]> Fields(IEnumerable<GeoProblem> problems) =>
        problems.GroupBy(p => p.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(p => p.Key).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction, or in the caller's when one is open (an import row, an approval's end); a refusal rolls back its own transaction and
    /// clears the context. Concurrency and database refusals are answered as the person services answer them.
    /// </summary>
    public static async Task<PeopleResult> InTransactionAsync(HrmDbContext db, Func<Task<PeopleResult>> work, Func<PostgresException, PeopleResult?>? refusal, CancellationToken ct)
    {
        try
        {
            if (db.Database.CurrentTransaction is not null)
            {
                var joined = await work().ConfigureAwait(false);
                if (joined.Outcome is not (PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending or PeopleOutcome.NoContent))
                {
                    db.ChangeTracker.Clear();
                }

                return joined;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await work().ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending or PeopleOutcome.NoContent)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }

            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(SiteErrors.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return refusal?.Invoke(pg) ?? PersonService.Refusal(pg);
        }
        catch (PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return refusal?.Invoke(pg) ?? PersonService.Refusal(pg);
        }
    }

    /// <summary>The database refusals of the site tables, as keys.</summary>
    public static PeopleResult? Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "uq_attendance_sites_location_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["locationId"] = [SiteRules.LocationTaken] }),
        "ck_attendance_sites_rules" => PeopleResult.Conflict(SiteRules.BadStatus),
        "ck_attendance_sites_temporary" => PeopleResult.Fields(new Dictionary<string, string[]> { ["expiresAt"] = [SiteRules.ExpiryRequired] }),
        "ck_attendance_sites_effective" => PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [SiteRules.ToBeforeFrom] }),
        "ex_geo_fences_site_id_fence_no" or "uq_geo_fences_site_id_fence_no_version_no" => PeopleResult.Conflict(SiteErrors.Concurrency),
        "ck_geo_fences_rules" => PeopleResult.Conflict(SiteRules.FenceStarted),
        "ck_site_applicability_rules" => PeopleResult.Conflict(SiteRules.ApplicabilityStarted),
        "ck_site_applicability_dates" => PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [SiteRules.ToBeforeFrom] }),
        "fk_site_applicability_employment_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [SiteRules.EmployeeUnknown] }),
        _ => null,
    };

    /// <summary>Takes the row lock of a site, in the open transaction.</summary>
    public static Task LockSiteAsync(HrmDbContext db, Guid siteId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.attendance_sites where id = {siteId} for update", ct);

    /// <summary>The site state the rules read.</summary>
    public static SiteState State(AttendanceSite s) => new(s.Status, s.EffectiveFrom, s.EffectiveTo, s.Temporary, s.ExpiresAt);

    public static FenceVersionRow Version(GeoFence f) => new(f.Id, f.FenceNo, f.VersionNo, f.ValidFrom, f.ValidTo, f.WithdrawnAt is not null);

    public static IReadOnlyList<Guid> Owners(AttendanceSite s) =>
        s.OwnerUserIds.RootElement.ValueKind == JsonValueKind.Array
            ? [.. s.OwnerUserIds.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out _)).Select(e => e.GetGuid())]
            : [];

    public static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The scope action of a permission code (<c>hrm.attendance_sites.temporary</c> is action <c>temporary</c> of resource <c>hrm.attendance_sites</c>).</summary>
    public static string Action(string permission) => permission[(permission.LastIndexOf('.') + 1)..];

    public static async Task<bool> HasAsync(IPermissionChecker permissions, string permission, CancellationToken ct) =>
        await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);
}
