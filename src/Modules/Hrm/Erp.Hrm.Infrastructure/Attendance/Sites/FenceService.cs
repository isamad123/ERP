using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// Geo-fence versions (slice S1.64a Build items 1, 2 and 5; FR-HRM-ATT-25, -26, -30 to -33; FR-KRN-GEO-01). A boundary is a circle or a polygon checked by the kernel's
/// <see cref="IGeoService"/> against the method's limits and the company's radius settings; it is never changed: a new version starts on a later day and ends the one
/// running then, versions that had not started are withdrawn, and only a version that has not started can be withdrawn by hand. A boundary's first version may start
/// today; a change starts tomorrow at the earliest (R-794), so no day that may already hold events is judged by two boundaries. Overlap with other sites' fences is a
/// warning (ATT-32). Coordinates are sealed at rest and never written to a log.
/// </summary>
internal sealed class FenceService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IOrgStructure org,
    IFieldEncryptorProvider keys,
    IGeoService geo,
    EmploymentApplier applier) : IFenceService
{
    /// <summary>The largest boundary file read (2 MB) and the most shapes in it: technical limits of the editor's import.</summary>
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxFileShapes = 50;
    private const int LabelLength = 200;
    private static readonly string[] Sources = ["drawn", "typed", "imported"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> AddAsync(Guid siteId, FenceWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.FencesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var label = write.Label?.Trim();
        var source = write.Source ?? "drawn";
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (label is { Length: > LabelLength })
        {
            errors["label"] = [SiteErrors.TooLong];
        }

        if (!Sources.Contains(source))
        {
            errors["source"] = [SiteErrors.Required];
        }

        var (shape, shapeErrors) = FenceGeometry.FromWrite(write.Shape, write.Center, write.RadiusM, write.Vertices);
        foreach (var (k, v) in shapeErrors ?? [])
        {
            errors[k] = v;
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var site = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, cancellationToken).ConfigureAwait(false);
            if (site is null || !await InScopeAsync(site.CompanyId, "manage", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(site.CompanyId, now, cancellationToken).ConfigureAwait(false);
            if (site.Status == SiteStatuses.Archived || (site.Status == SiteStatuses.Inactive && site.EffectiveTo is { } end && end <= today))
            {
                return PeopleResult.Conflict(SiteRules.SiteClosed);
            }

            var problems = geo.Validate(shape!, await LimitsAsync(site.CompanyId, cancellationToken).ConfigureAwait(false));
            if (problems.Count > 0)
            {
                return PeopleResult.Fields(SiteSupport.Fields(problems));
            }

            await SiteSupport.LockSiteAsync(db, site.Id, cancellationToken).ConfigureAwait(false);
            if (await MayChangeAsync(site.Id, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            var all = await db.Set<GeoFence>().Where(f => f.SiteId == site.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            int fenceNo;
            if (write.FenceNo is { } asked)
            {
                if (!all.Any(f => f.FenceNo == asked))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["fenceNo"] = [SiteRules.FenceNumber] });
                }

                fenceNo = asked;
            }
            else
            {
                fenceNo = all.Select(f => f.FenceNo).DefaultIfEmpty(0).Max() + 1;
                if (fenceNo > SiteRules.MaxFences)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["fenceNo"] = [SiteRules.FenceNumber] });
                }
            }

            var versions = all.Where(f => f.FenceNo == fenceNo).ToList();
            // A boundary's first version may start today only while the site itself is not yet in force (review S1.64 L4): a new boundary of a site already
            // judging today's events starts tomorrow, like any change (R-794).
            var siteStarted = site.Status is SiteStatuses.Active or SiteStatuses.Inactive && site.EffectiveFrom is { } started && started <= today;
            var first = versions.All(v => v.WithdrawnAt is not null) && !siteStarted;
            var from = write.ValidFrom ?? (first ? today : today.AddDays(1));
            if (SiteRules.NewVersionProblem(from, today, first) is { } dateProblem)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [dateProblem] });
            }

            if (site.EffectiveTo is { } siteEnd && from >= siteEnd)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [SiteRules.FenceOutsideSite] });
            }

            var (endIds, withdrawIds) = SiteRules.Supersede(versions.Select(SiteSupport.Version), from);
            foreach (var old in versions.Where(v => withdrawIds.Contains(v.Id)))
            {
                old.WithdrawnAt = now;
                old.WithdrawnBy = actor.UserId;
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            foreach (var old in versions.Where(v => endIds.Contains(v.Id)))
            {
                old.ValidTo = from;
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the earlier versions end before the new one starts (exclusion constraint)
            var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
            var row = new GeoFence
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = site.CompanyId,
                SiteId = site.Id,
                FenceNo = fenceNo,
                VersionNo = SiteRules.NextVersion(versions.Select(SiteSupport.Version), fenceNo),
                Shape = shape!.Kind,
                Geometry = FenceGeometry.Seal(shape, enc),
                RadiusM = shape.Kind == GeoShapeKinds.Circle ? shape.RadiusM : null,
                VertexCount = shape.Kind == GeoShapeKinds.Polygon ? GeoRulesRing.Count(shape) : null,
                Label = string.IsNullOrEmpty(label) ? null : label,
                Source = source,
                ValidFrom = from,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var overlaps = await OverlapsAsync(site.CompanyId, site.Id, shape, from, enc, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { fence = SiteService.FenceBody(row, shape, from <= today, today), overlaps });
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid fenceId, FenceAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.FencesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (action.RowVersion is null)
        {
            return PeopleResult.Invalid(SiteErrors.RowVersionRequired);
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var probe = await db.Set<GeoFence>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == fenceId, cancellationToken).ConfigureAwait(false);
            if (probe is null || !await InScopeAsync(probe.CompanyId, "manage", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            await SiteSupport.LockSiteAsync(db, probe.SiteId, cancellationToken).ConfigureAwait(false);
            if (await MayChangeAsync(probe.SiteId, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            var versions = await db.Set<GeoFence>().Where(f => f.SiteId == probe.SiteId && f.FenceNo == probe.FenceNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            var row = versions.First(v => v.Id == fenceId);
            if (row.RowVersion != action.RowVersion)
            {
                return PeopleResult.Conflict(SiteErrors.Concurrency);
            }

            if (row.WithdrawnAt is not null)
            {
                return PeopleResult.Conflict(SiteRules.FenceWithdrawn);
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
            if (row.ValidFrom <= today)
            {
                return PeopleResult.Conflict(SiteRules.FenceStarted);
            }

            row.WithdrawnAt = now;
            row.WithdrawnBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // The version this one would have ended runs on as before.
            if (versions.FirstOrDefault(v => v.WithdrawnAt is null && v.ValidTo == row.ValidFrom) is { } previous)
            {
                previous.ValidTo = row.ValidTo;
                EmploymentApplier.Bump(previous, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: SiteService.FenceBody(row, FenceGeometry.Open(row, enc), false, today));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CheckAsync(FenceCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.FencesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (check.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [SiteErrors.Required] });
        }

        if (!await InScopeAsync(company, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var (shape, errors) = FenceGeometry.FromWrite(check.Shape, check.Center, check.RadiusM, check.Vertices);
        if (errors is not null)
        {
            return PeopleResult.Fields(errors);
        }

        var problems = geo.Validate(shape!, await LimitsAsync(company, cancellationToken).ConfigureAwait(false));
        if (problems.Count > 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { valid = false, problems = SiteSupport.Fields(problems), overlaps = Array.Empty<object>() });
        }

        var day = check.AsOf ?? await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var overlaps = await OverlapsAsync(company, check.SiteId, shape!, day, enc, cancellationToken).ConfigureAwait(false);
        var centre = GeoRulesRing.Centre(shape!);
        return new PeopleResult(PeopleOutcome.Done, Body: new { valid = true, problems = new Dictionary<string, string[]>(), overlaps, centre = FenceGeometry.Point(centre) });
    }

    public async Task<PeopleResult> ReadFileAsync(GeoFileRead read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.FencesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (read.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [SiteErrors.Required] });
        }

        if (!await InScopeAsync(company, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var result = geo.ReadGeoJson(read.Text ?? string.Empty, MaxFileBytes, MaxFileShapes, await LimitsAsync(company, cancellationToken).ConfigureAwait(false));
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            valid = result.Problems.Count == 0,
            shapes = result.Shapes.Select(s => new { name = s.Name, geometry = FenceGeometry.Body(s.Shape) }),
            problems = result.Problems.Select(p => new { key = p.Key, path = p.Path }),
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Whether the caller may change this site's boundaries, read after the site's row is locked (review S1.64 M2; FR-HRM-ATT-29, FR-XM-32): never while a temporary
    /// site waits for its approval (the approval covers the boundary asked for); HR (the site management right in scope) changes any other site's; a holder of only the
    /// temporary right changes only the boundaries of their own temporary site while it is a draft, so an approved site's boundary is HR's (R-798).
    /// </summary>
    private async Task<PeopleResult?> MayChangeAsync(Guid siteId, CancellationToken ct)
    {
        var site = await db.Set<AttendanceSite>().AsNoTracking().FirstAsync(s => s.Id == siteId, ct).ConfigureAwait(false);
        if (site.Status == SiteStatuses.Pending)
        {
            return PeopleResult.Conflict(SiteRules.NotDraft);
        }

        if (await SiteSupport.HasAsync(permissions, SitePermissions.SitesManage, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(site, AttendanceSiteAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return null;
        }

        return site.Temporary && site.Status == SiteStatuses.Draft && site.CreatedBy == actor.UserId ? null : PeopleResult.Conflict(SiteRules.FenceNotYours);
    }

    private async Task<bool> InScopeAsync(Guid companyId, string action, CancellationToken ct) =>
        await scope.AllowsAsync(new GeoFence { CompanyId = companyId }, GeoFenceAccess.Scope, action, Source, ct).ConfigureAwait(false);

    private async Task<GeoLimits> LimitsAsync(Guid companyId, CancellationToken ct)
    {
        var context = new SettingContext(companyId, null);
        var min = (await settings.GetAsync(HrmSettingKeys.HrmAttFenceMinRadiusM, context, ct).ConfigureAwait(false)).Value;
        var max = (await settings.GetAsync(HrmSettingKeys.HrmAttFenceMaxRadiusM, context, ct).ConfigureAwait(false)).Value;
        return SiteSupport.Limits(min.ValueKind == JsonValueKind.Number ? min.GetInt32() : 0, max.ValueKind == JsonValueKind.Number ? max.GetInt32() : 0);
    }

    /// <summary>The other sites of the company whose live boundaries (in force on or after the day) overlap the shape (ATT-32: a warning, never a refusal).</summary>
    private static GeoShape? OpenOrNull(GeoFence fence, IFieldEncryptor enc)
    {
        try
        {
            return FenceGeometry.Open(fence, enc);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or FormatException)
        {
            return null;
        }
    }

    private async Task<List<object>> OverlapsAsync(Guid companyId, Guid? exceptSite, GeoShape shape, DateOnly day, IFieldEncryptor enc, CancellationToken ct)
    {
        var others = await (from f in db.Set<GeoFence>().AsNoTracking()
                            join s in db.Set<AttendanceSite>().AsNoTracking() on f.SiteId equals s.Id
                            where f.CompanyId == companyId && f.SiteId != exceptSite && f.WithdrawnAt == null && (f.ValidTo == null || f.ValidTo > day)
                                  && s.Status != SiteStatuses.Archived
                            select new { Fence = f, s.LocationId }).ToListAsync(ct).ConfigureAwait(false);
        // Overlap is only a warning (ATT-32): a boundary that cannot be read (a damaged row) is left out rather than blocking every boundary change of the company
        // (review S1.64 L6).
        var hits = others.Where(o => OpenOrNull(o.Fence, enc) is { } other && geo.Overlaps(shape, other)).ToList();
        if (hits.Count == 0)
        {
            return [];
        }

        var locations = (await org.FindAsync(OrgRecordKind.Location, [.. hits.Select(h => h.LocationId).Distinct()], ct).ConfigureAwait(false)).ToDictionary(l => l.Id);
        return [.. hits.Select(h => (object)new { siteId = h.Fence.SiteId, fenceNo = h.Fence.FenceNo, versionNo = h.Fence.VersionNo, locationCode = locations.GetValueOrDefault(h.LocationId)?.Code })];
    }
}

/// <summary>Small helpers over the kernel's shape that the HR services need without the kernel's rules class (the kernel answers through <see cref="IGeoService"/>).</summary>
internal static class GeoRulesRing
{
    /// <summary>The polygon's vertex count without a repeated closing vertex.</summary>
    public static int Count(GeoShape shape) => shape.Vertices.Count > 1 && shape.Vertices[0] == shape.Vertices[^1] ? shape.Vertices.Count - 1 : shape.Vertices.Count;

    /// <summary>A shape's centre: a circle's centre, a polygon's vertex average (where the map opens).</summary>
    public static GeoPoint Centre(GeoShape shape)
    {
        if (shape.Kind == GeoShapeKinds.Circle)
        {
            return shape.Center!;
        }

        var ring = shape.Vertices.Take(Count(shape)).ToList();
        return new GeoPoint(Math.Round(ring.Average(p => p.Latitude), 6, MidpointRounding.AwayFromZero), Math.Round(ring.Average(p => p.Longitude), 6, MidpointRounding.AwayFromZero));
    }
}
