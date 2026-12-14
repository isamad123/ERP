using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// The import type <c>hrm.sites</c> (slice S1.64a Build item 5; FR-HRM-ATT-34): one row is one attendance site on an existing location and, when the row gives a centre and a
/// radius, its first circular boundary, written through the same site and fence services as the editor (permissions, scope, the geometry checks and the radius settings
/// apply), on the import engine's transaction. The check run is the preview. Sites are never deleted by a rollback (they are never deleted, FR-HRM-ATT-30), so the row
/// reports no record.
/// </summary>
internal sealed class SiteImportWriter(HrmDbContext db, ISiteService sites, IFenceService fences) : IModuleImportWriter
{
    public string Code => SiteNames.SitesImport;

    public async Task<ModuleImportOutcome> WriteAsync(ModuleImportRow row, Guid? existingId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(transaction);
        await SiteImportSupport.AttachAsync(db, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            var v = row.Values;
            var lat = SiteImportSupport.Number(v, "latitude");
            var lon = SiteImportSupport.Number(v, "longitude");
            var radius = SiteImportSupport.Number(v, "radiusM");
            if ((lat is null) != (lon is null) || (lat is null) != (radius is null))
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("radius_m", SiteImportSupport.CircleIncomplete));
            }

            // The site and its boundary are one row: a refused boundary takes the site back with it.
            await transaction.SaveAsync("hrm_site_row", cancellationToken).ConfigureAwait(false);
            var created = await sites.CreateAsync(new SiteWrite(
                SiteImportSupport.Id(v, "companyId"), SiteImportSupport.Id(v, "locationId"), SiteImportSupport.Text(v, "kind"), false, null, null, SiteImportSupport.Text(v, "note"), null), cancellationToken).ConfigureAwait(false);
            if (created.Outcome != PeopleOutcome.Created)
            {
                return SiteImportSupport.Refused(created);
            }

            var siteId = SiteImportSupport.Json(created.Body).GetProperty("id").GetGuid();
            if (lat is not null)
            {
                var fence = await fences.AddAsync(siteId, new FenceWrite(null, GeoShapeKinds.Circle, new PointWrite(lat, lon), radius, null, SiteImportSupport.Date(v, "validFrom"),
                    SiteImportSupport.Text(v, "fenceLabel"), "imported"), cancellationToken).ConfigureAwait(false);
                if (fence.Outcome != PeopleOutcome.Created)
                {
                    db.ChangeTracker.Clear();
                    await transaction.RollbackAsync("hrm_site_row", cancellationToken).ConfigureAwait(false);
                    return SiteImportSupport.Refused(fence);
                }
            }

            return ModuleImportOutcome.Done("created");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}

/// <summary>
/// The import type <c>hrm.site_applicability</c> (slice S1.64a Build item 5; FR-HRM-ATT-27, -34): one row says who a site applies to: one employee by number, or a rule of a
/// unit (with its sub-units when asked) and an employee type, primary or secondary, with a precedence and dates; written through the applicability service on the import
/// engine's transaction. The check run is the preview of the bulk assignment.
/// </summary>
internal sealed class SiteApplicabilityImportWriter(HrmDbContext db, ISiteApplicabilityService applicability) : IModuleImportWriter
{
    public string Code => SiteNames.ApplicabilityImport;

    public async Task<ModuleImportOutcome> WriteAsync(ModuleImportRow row, Guid? existingId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(transaction);
        await SiteImportSupport.AttachAsync(db, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            var v = row.Values;
            var company = SiteImportSupport.Id(v, "companyId");
            var location = SiteImportSupport.Id(v, "locationId");
            var site = await db.Set<AttendanceSite>().AsNoTracking().Where(s => s.LocationId == location && s.CompanyId == company).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("location", SiteImportSupport.NoSite));
            }

            Guid? employment = null;
            JsonElement? rule = null;
            var employeeNo = SiteImportSupport.Text(v, "employeeNo");
            var unit = SiteImportSupport.Id(v, "unitId");
            var employeeType = SiteImportSupport.Text(v, "employeeType");
            if (employeeNo is not null)
            {
                if (unit is not null || employeeType is not null)
                {
                    return ModuleImportOutcome.Failed(new ModuleImportError("employee_no", SiteRules.ApplicabilityTarget));
                }

                employment = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && e.EmployeeNo == employeeNo).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (employment is null)
                {
                    return ModuleImportOutcome.Failed(new ModuleImportError("employee_no", SiteRules.EmployeeUnknown));
                }
            }
            else
            {
                if (unit is null && employeeType is null)
                {
                    return ModuleImportOutcome.Failed(new ModuleImportError("unit", SiteRules.ApplicabilityTarget)); // a row never reaches everyone by accident
                }

                var conditions = new JsonArray();
                if (unit is { } u)
                {
                    conditions.Add(new JsonObject { ["attribute"] = "unit", ["operator"] = "equals", ["values"] = new JsonArray(u.ToString()), ["subUnits"] = SiteImportSupport.Bool(v, "withSubUnits") });
                }

                if (employeeType is not null)
                {
                    conditions.Add(new JsonObject { ["attribute"] = "employee_type", ["operator"] = "equals", ["values"] = new JsonArray(employeeType) });
                }

                rule = JsonSerializer.SerializeToElement(new JsonObject { ["conditions"] = conditions });
            }

            var precedence = SiteImportSupport.Number(v, "precedence");
            var added = await applicability.AddAsync(site.Value, new ApplicabilityWrite(SiteImportSupport.Text(v, "kind"), rule, employment,
                precedence is { } p && p == Math.Truncate(p) && p is >= 1 and <= 1000 ? (int)p : null, SiteImportSupport.Date(v, "validFrom"), SiteImportSupport.Date(v, "validTo")), cancellationToken).ConfigureAwait(false);
            return added.Outcome == PeopleOutcome.Created ? ModuleImportOutcome.Done("created") : SiteImportSupport.Refused(added);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}

internal static class SiteImportSupport
{
    public const string CircleIncomplete = "errors.hrm.site_import.circle_incomplete";
    public const string NoSite = "errors.hrm.site_import.no_site";

    private static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["companyId"] = "company", ["locationId"] = "location", ["kind"] = "kind", ["note"] = "note", ["center"] = "latitude", ["radiusM"] = "radius_m", ["validFrom"] = "valid_from",
        ["validTo"] = "valid_to", ["label"] = "fence_label", ["precedence"] = "precedence", ["rule"] = "unit", ["employmentId"] = "employee_no", ["fenceNo"] = "radius_m",
    };

    /// <summary>A service's refusal as the row's errors (field keys turned into the template's column names where they match).</summary>
    public static ModuleImportOutcome Refused(PeopleResult result)
    {
        if (result.FieldErrors is { Count: > 0 } fields)
        {
            return ModuleImportOutcome.Failed([.. fields.SelectMany(f => f.Value.Select(k => new ModuleImportError(Columns.GetValueOrDefault(f.Key.Split('.')[0]), k)))]);
        }

        return ModuleImportOutcome.Failed(new ModuleImportError(null, result.Error ?? "errors.data.invalid_request"));
    }

    public static async Task AttachAsync(HrmDbContext db, DbTransaction transaction, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is { } current && ReferenceEquals(current.GetDbTransaction(), transaction))
        {
            return;
        }

        if (db.Database.CurrentTransaction is not null)
        {
            await db.Database.UseTransactionAsync(null, ct).ConfigureAwait(false);
        }

        if (!ReferenceEquals(db.Database.GetDbConnection(), transaction.Connection))
        {
            db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        }

        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
    }

    public static JsonElement Json(object? body) => SiteSupport.Json(body);

    public static string? Text(JsonObject v, string name) => v[name] is JsonValue j && j.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t) ? t.Trim() : null;

    public static Guid? Id(JsonObject v, string name) => Guid.TryParse(Text(v, name), out var g) ? g : null;

    public static DateOnly? Date(JsonObject v, string name) => DateOnly.TryParseExact(Text(v, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static decimal? Number(JsonObject v, string name) => v[name] switch
    {
        JsonValue j when j.TryGetValue<decimal>(out var d) => d,
        JsonValue j when j.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var p) => p,
        _ => null,
    };

    public static bool Bool(JsonObject v, string name) => v[name] is JsonValue j && ((j.TryGetValue<bool>(out var b) && b) || (j.TryGetValue<string>(out var s) && s is "true" or "yes" or "1"));
}
