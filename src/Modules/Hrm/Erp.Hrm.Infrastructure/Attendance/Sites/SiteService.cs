using System.Globalization;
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
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// Attendance sites (slice S1.64a Build items 2 and 5; FR-HRM-ATT-23, -24, -29, -30, -33). A site extends one <c>org.locations</c> row of its company (no second location
/// master, ATT-23; the kernel answers the location through <see cref="IOrgStructure"/>, D-10). Lifecycle: draft, pending (a temporary site waiting for the route
/// <c>hrm.temporary_site</c> while <c>hrm.att.temporary_site_approval</c> is on), active from a day, inactive from a later day, archived. A deactivation that has taken
/// effect is final: the past is never re-opened (R-796). Every change is in the change log with before and after (ATT-33); a fence's boundary is logged sealed.
/// </summary>
internal sealed class SiteService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IWorkflowService workflow,
    IOrgStructure org,
    IUserDirectory users,
    IFieldEncryptorProvider keys,
    IEnumerable<IAddressSearch> addressSearch,
    EmploymentApplier applier) : ISiteService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(SiteQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.SitesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = db.Set<AttendanceSite>().AsNoTracking();
        if (query.CompanyId is { } company)
        {
            rows = rows.Where(r => r.CompanyId == company);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            rows = rows.Where(r => r.Status == query.Status);
        }

        if (!string.IsNullOrEmpty(query.Kind))
        {
            rows = rows.Where(r => r.Kind == query.Kind);
        }

        rows = await scope.ApplyAsync(rows, AttendanceSiteAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var (page, size) = SiteSupport.Paging(query.Page, query.PageSize);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await rows.OrderBy(r => r.CompanyId).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var locations = await LocationsAsync(items.Select(i => i.LocationId), cancellationToken).ConfigureAwait(false);
        var siteIds = items.Select(i => i.Id).ToList();
        var fences = await db.Set<GeoFence>().AsNoTracking().Where(f => siteIds.Contains(f.SiteId) && f.WithdrawnAt == null)
            .Select(f => new { f.SiteId, f.FenceNo, f.ValidTo }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var todays = new Dictionary<Guid, DateOnly>();
        var list = new List<object>();
        foreach (var s in items)
        {
            if (!todays.TryGetValue(s.CompanyId, out var today))
            {
                todays[s.CompanyId] = today = await applier.TodayAsync(s.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            }

            var boundaries = fences.Where(f => f.SiteId == s.Id && (f.ValidTo == null || f.ValidTo > today)).Select(f => f.FenceNo).Distinct().Count();
            list.Add(Body(s, locations.GetValueOrDefault(s.LocationId), boundaries, today, clock.UtcNow));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page, pageSize = size, items = list });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var (site, refused) = await ReadableAsync(id, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            return refused;
        }

        var today = await applier.TodayAsync(site!.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var location = (await LocationsAsync([site.LocationId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(site.LocationId);
        object? fences = null;
        if (await SiteSupport.HasAsync(permissions, SitePermissions.FencesRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(new GeoFence { CompanyId = site.CompanyId }, GeoFenceAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            var rows = await db.Set<GeoFence>().AsNoTracking().Where(f => f.SiteId == site.Id).OrderBy(f => f.FenceNo).ThenBy(f => f.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
            var current = SiteRules.InForce(rows.Select(SiteSupport.Version), today).Select(v => v.Id).ToHashSet();
            fences = rows.Select(f => FenceBody(f, FenceGeometry.Open(f, enc), current.Contains(f.Id), today)).ToList();
        }

        object? applicability = null;
        if (await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(new SiteApplicability { CompanyId = site.CompanyId }, SiteApplicabilityAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            var rows = await db.Set<SiteApplicability>().AsNoTracking().Where(r => r.SiteId == site.Id).OrderBy(r => r.Kind).ThenBy(r => r.Precedence).ThenBy(r => r.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
            applicability = rows.Select(r => SiteApplicabilityService.Body(r, today)).ToList();
        }

        var limits = await LimitsAsync(site.CompanyId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            site = Body(site, location, null, today, clock.UtcNow),
            fences,
            applicability,
            limits = new { minRadiusM = limits.MinRadiusM, maxRadiusM = limits.MaxRadiusM },
            map = await MapAsync(cancellationToken).ConfigureAwait(false),
            today,
        });
    }

    public async Task<PeopleResult> CreateAsync(SiteWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var temporary = write.Temporary == true;
        var permission = await CreatePermissionAsync(temporary, cancellationToken).ConfigureAwait(false);
        if (permission is null)
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var row = new AttendanceSite
        {
            Id = Guid.CreateVersion7(now),
            Status = SiteStatuses.Draft,
            Temporary = temporary,
            OwnerUserIds = JsonDocument.Parse("[]"),
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var problem = await ApplyAsync(row, write, creating: true, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (!await scope.AllowsAsync(row, AttendanceSiteAccess.Scope, SiteSupport.Action(permission), Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var location = (await LocationsAsync([row.LocationId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(row.LocationId);
            return new PeopleResult(PeopleOutcome.Created, Body: Body(row, location, 0, today, clock.UtcNow));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, SiteWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, write.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status == SiteStatuses.Archived)
            {
                return PeopleResult.Conflict(SiteRules.BadStatus);
            }

            // A supervisor with the temporary right changes only their own temporary draft; the expiry of an approved site is HR's (R-798).
            var manager = await ManagesAsync(row, cancellationToken).ConfigureAwait(false);
            if (!manager && !(row.Temporary && row.Status == SiteStatuses.Draft && row.CreatedBy == actor.UserId
                              && await SiteSupport.HasAsync(permissions, SitePermissions.SitesTemporary, cancellationToken).ConfigureAwait(false)))
            {
                return PeopleResult.Forbidden();
            }

            if (row.Status == SiteStatuses.Pending)
            {
                return PeopleResult.Conflict(SiteRules.NotDraft);
            }

            var problem = await ApplyAsync(row, write, creating: false, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            var location = (await LocationsAsync([row.LocationId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(row.LocationId);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row, location, null, today, clock.UtcNow));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ActivateAsync(Guid id, SiteAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            return await SiteSupport.InTransactionAsync(db, async () =>
            {
                var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
                if (refused is not null)
                {
                    return refused;
                }

                var manager = await ManagesAsync(row!, cancellationToken).ConfigureAwait(false);
                var ownTemporary = row!.Temporary && row.CreatedBy == actor.UserId && await SiteSupport.HasAsync(permissions, SitePermissions.SitesTemporary, cancellationToken).ConfigureAwait(false);
                if (!manager && !ownTemporary)
                {
                    return PeopleResult.Forbidden();
                }

                var now = clock.UtcNow;
                var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
                if (row.Status == SiteStatuses.Inactive)
                {
                    // Only a deactivation that has not taken effect can be taken back (R-796).
                    if (!manager || row.EffectiveTo is not { } end || end <= today)
                    {
                        return PeopleResult.Conflict(SiteRules.BadStatus);
                    }

                    row.Status = SiteStatuses.Active;
                    row.EffectiveTo = null;
                    row.EndReason = null;
                    EmploymentApplier.Bump(row, now, actor.UserId);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return new PeopleResult(PeopleOutcome.Done, Body: Body(row, null, null, today, clock.UtcNow));
                }

                if (row.Status != SiteStatuses.Draft)
                {
                    return PeopleResult.Conflict(SiteRules.BadStatus);
                }

                var from = action.From ?? today;
                if (from < today)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [SiteRules.FromInPast] });
                }

                if (row.Temporary && row.ExpiresAt is { } expires && expires <= now)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["expiresAt"] = [SiteRules.ExpiryPassed] });
                }

                if (row.Temporary && row.ExpiresAt is { } expiry && from > await applier.TodayAsync(row.CompanyId, expiry, cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [SiteRules.ExpiryPassed] });
                }

                // A boundary must be in force on the first day itself (review S1.64 L4), not only later.
                if (!await db.Set<GeoFence>().AnyAsync(f => f.SiteId == row.Id && f.WithdrawnAt == null && f.ValidFrom <= from && (f.ValidTo == null || f.ValidTo > from), cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(SiteRules.NoFence);
                }

                row.EffectiveFrom = from;
                if (row.Temporary && await ApprovalNeededAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
                {
                    row.Status = SiteStatuses.Pending;
                    EmploymentApplier.Bump(row, now, actor.UserId);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    var name = (await LocationsAsync([row.LocationId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(row.LocationId);
                    var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["company"] = SiteSupport.Json(row.CompanyId.ToString()),
                        ["site_name"] = SiteSupport.Json(name?.Code ?? row.LocationId.ToString()),
                        ["expires_at"] = SiteSupport.Json(row.ExpiresAt!.Value.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
                        ["requester"] = SiteSupport.Json(row.CreatedBy.ToString()),
                    };
                    var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                    var subjects = new[] { row.CreatedBy, actor.UserId }.Distinct().ToList(); // nobody approves a site they asked for (FR-XM-32)
                    var started = row.WorkflowInstanceId is not null
                        ? await workflow.ResubmitAsync(SiteNames.TemporarySiteDocumentType, row.Id, values, tx, cancellationToken).ConfigureAwait(false)
                        : await workflow.StartAsync(new WorkflowStartRequest(SiteNames.TemporarySiteDocumentType, row.Id, row.CompanyId, subjects, values), tx, cancellationToken).ConfigureAwait(false);
                    row.WorkflowInstanceId = started.InstanceId;
                    EmploymentApplier.Bump(row, now, actor.UserId);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return new PeopleResult(PeopleOutcome.Pending, Body: Body(row, name, null, today, clock.UtcNow));
                }

                if (!manager)
                {
                    return PeopleResult.Forbidden(); // without the approval route only a site manager makes a site active
                }

                row.Status = SiteStatuses.Active;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Done, Body: Body(row, null, null, today, clock.UtcNow));
            }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }

    public async Task<PeopleResult> DeactivateAsync(Guid id, SiteAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var reason = action.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > SiteSupport.TextLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? SiteErrors.Required : SiteErrors.TooLong] });
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (!await ManagesAsync(row!, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            if (row!.Status != SiteStatuses.Active)
            {
                return PeopleResult.Conflict(SiteRules.BadStatus);
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
            // From tomorrow at the earliest (review S1.64 M3, as for boundaries, R-794): today may already hold punches judged by this site.
            var from = action.From ?? today.AddDays(1);
            if (from <= today)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [SiteRules.EndFromTomorrow] });
            }

            if (from <= row.EffectiveFrom)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [SiteRules.ToBeforeFrom] });
            }

            row.Status = SiteStatuses.Inactive;
            row.EffectiveTo = from;
            row.EndReason = reason;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row, null, null, today, clock.UtcNow));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ArchiveAsync(Guid id, SiteAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var reason = action.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > SiteSupport.TextLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? SiteErrors.Required : SiteErrors.TooLong] });
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (!await ManagesAsync(row!, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(row!.CompanyId, now, cancellationToken).ConfigureAwait(false);
            // A draft that never validated anything, or a site whose last day has passed; a pending one is withdrawn through its request.
            if (!(row.Status == SiteStatuses.Draft || (row.Status == SiteStatuses.Inactive && row.EffectiveTo is { } end && end <= today)))
            {
                return PeopleResult.Conflict(SiteRules.BadStatus);
            }

            row.Status = SiteStatuses.Archived;
            row.EndReason = reason;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row, null, null, today, clock.UtcNow));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AddressSearchAsync(string? query, CancellationToken cancellationToken)
    {
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.FencesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var provider = addressSearch.FirstOrDefault();
        var text = query?.Trim();
        if (provider is null || string.IsNullOrEmpty(text))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { configured = provider is not null, results = Array.Empty<object>() });
        }

        if (text.Length > 200)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["q"] = [SiteErrors.TooLong] });
        }

        var found = await provider.SearchAsync(text, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, 10, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { configured = true, results = found.Select(f => new { label = f.Label, point = FenceGeometry.Point(f.Point) }) });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The permission a creation uses: site management, or the temporary right for a temporary site; null when the caller has neither.</summary>
    private async Task<string?> CreatePermissionAsync(bool temporary, CancellationToken ct)
    {
        if (await SiteSupport.HasAsync(permissions, SitePermissions.SitesManage, ct).ConfigureAwait(false))
        {
            return SitePermissions.SitesManage;
        }

        return temporary && await SiteSupport.HasAsync(permissions, SitePermissions.SitesTemporary, ct).ConfigureAwait(false) ? SitePermissions.SitesTemporary : null;
    }

    private async Task<bool> ManagesAsync(AttendanceSite row, CancellationToken ct) =>
        await SiteSupport.HasAsync(permissions, SitePermissions.SitesManage, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(row, AttendanceSiteAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private async Task<bool> ApprovalNeededAsync(Guid companyId, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmAttTemporarySiteApproval, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;

    /// <summary>A site the caller may read: with the read permission in scope, or a temporary site they created themselves.</summary>
    private async Task<(AttendanceSite? Row, PeopleResult? Refused)> ReadableAsync(Guid id, CancellationToken ct)
    {
        var row = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return (null, PeopleResult.NotFound);
        }

        if (await SiteSupport.HasAsync(permissions, SitePermissions.SitesRead, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(row, AttendanceSiteAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return (row, null);
        }

        return row.Temporary && row.CreatedBy == actor.UserId && await SiteSupport.HasAsync(permissions, SitePermissions.SitesTemporary, ct).ConfigureAwait(false)
            ? (row, null)
            : (null, PeopleResult.NotFound);
    }

    private async Task<(AttendanceSite? Row, PeopleResult? Refused)> LockedAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, PeopleResult.Invalid(SiteErrors.RowVersionRequired));
        }

        var (readable, refused) = await ReadableAsync(id, ct).ConfigureAwait(false);
        if (refused is not null)
        {
            return (null, refused);
        }

        await SiteSupport.LockSiteAsync(db, readable!.Id, ct).ConfigureAwait(false);
        var row = await db.Set<AttendanceSite>().FirstAsync(r => r.Id == id, ct).ConfigureAwait(false);
        return row.RowVersion != rowVersion ? (null, PeopleResult.Conflict(SiteErrors.Concurrency)) : (row, null);
    }

    /// <summary>Checks and copies the written values (company and location only when creating); null when they are fine.</summary>
    private async Task<PeopleResult?> ApplyAsync(AttendanceSite row, SiteWrite write, bool creating, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = write.Kind?.Trim() ?? (creating ? null : row.Kind);
        if (kind is null || !SiteKinds.All.Contains(kind))
        {
            errors["kind"] = [kind is null ? SiteErrors.Required : SiteRules.KindUnknown];
        }

        var note = write.Note?.Trim();
        if (note is { Length: > SiteSupport.TextLength })
        {
            errors["note"] = [SiteErrors.TooLong];
        }

        var owners = write.OwnerUserIds ?? (creating ? [] : SiteSupport.Owners(row));
        if (owners.Count > SiteRules.MaxOwners)
        {
            errors["ownerUserIds"] = [SiteRules.TooManyOwners];
        }

        var expires = creating ? write.ExpiresAt : write.ExpiresAt ?? row.ExpiresAt;
        if (row.Temporary && expires is null)
        {
            errors["expiresAt"] = [SiteRules.ExpiryRequired];
        }
        else if (!row.Temporary && expires is not null)
        {
            errors["expiresAt"] = [SiteRules.ExpiryNotTemporary];
        }
        else if (row.Temporary && expires <= clock.UtcNow && (creating || write.ExpiresAt is not null))
        {
            errors["expiresAt"] = [SiteRules.ExpiryPassed];
        }

        if (creating)
        {
            if (write.CompanyId is null)
            {
                errors["companyId"] = [SiteErrors.Required];
            }

            if (write.LocationId is null)
            {
                errors["locationId"] = [SiteErrors.Required];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (creating)
        {
            var companies = await org.FindAsync(OrgRecordKind.Company, [write.CompanyId!.Value], ct).ConfigureAwait(false);
            if (companies.Count == 0)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [SiteErrors.NotInCompany] });
            }

            if ((await org.FindAsync(OrgRecordKind.Location, [write.LocationId!.Value], ct).ConfigureAwait(false)) is not [{ IsActive: true } location] || location.CompanyId != write.CompanyId)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["locationId"] = [SiteRules.LocationUnknown] });
            }

            if (await db.Set<AttendanceSite>().AnyAsync(s => s.LocationId == write.LocationId, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["locationId"] = [SiteRules.LocationTaken] });
            }

            row.CompanyId = write.CompanyId.Value;
            row.LocationId = write.LocationId.Value;
        }

        var known = SiteSupport.Owners(row);
        foreach (var owner in owners.Distinct().Where(o => !known.Contains(o)))
        {
            if (!await users.IsLinkableAsync(owner, null, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["ownerUserIds"] = [SiteRules.OwnerUnknown] });
            }
        }

        row.Kind = kind!;
        row.ExpiresAt = expires;
        row.Note = note ?? (creating ? null : row.Note);
        row.OwnerUserIds = JsonDocument.Parse(JsonSerializer.Serialize(owners.Distinct().Select(o => o.ToString()).ToList()));
        return null;
    }

    private async Task<Dictionary<Guid, OrgRecord>> LocationsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return list.Count == 0 ? [] : (await org.FindAsync(OrgRecordKind.Location, list, ct).ConfigureAwait(false)).ToDictionary(l => l.Id);
    }

    private async Task<GeoLimits> LimitsAsync(Guid companyId, CancellationToken ct)
    {
        var context = new SettingContext(companyId, null);
        var min = (await settings.GetAsync(HrmSettingKeys.HrmAttFenceMinRadiusM, context, ct).ConfigureAwait(false)).Value;
        var max = (await settings.GetAsync(HrmSettingKeys.HrmAttFenceMaxRadiusM, context, ct).ConfigureAwait(false)).Value;
        return SiteSupport.Limits(min.ValueKind == JsonValueKind.Number ? min.GetInt32() : 0, max.ValueKind == JsonValueKind.Number ? max.GetInt32() : 0);
    }

    /// <summary>The customer's map tile source (kernel settings <c>cfg.map.*</c>; finding 7): empty means the plain grid.</summary>
    private async Task<object> MapAsync(CancellationToken ct)
    {
        var context = new SettingContext(null, null);
        var url = (await settings.GetAsync("cfg.map.tile_url", context, ct).ConfigureAwait(false)).Value;
        var attribution = (await settings.GetAsync("cfg.map.tile_attribution", context, ct).ConfigureAwait(false)).Value;
        return new
        {
            tileUrl = url.ValueKind == JsonValueKind.String && url.GetString() is { Length: > 0 } u ? u : null,
            attribution = attribution.ValueKind == JsonValueKind.String && attribution.GetString() is { Length: > 0 } a ? a : null,
        };
    }

    internal static object Body(AttendanceSite s, OrgRecord? location, int? boundaries, DateOnly today, DateTimeOffset now) => new
    {
        id = s.Id,
        companyId = s.CompanyId,
        locationId = s.LocationId,
        locationCode = location?.Code,
        locationName = location?.Name,
        kind = s.Kind,
        status = s.Status,
        effectiveFrom = s.EffectiveFrom,
        effectiveTo = s.EffectiveTo,
        temporary = s.Temporary,
        expiresAt = s.ExpiresAt,
        ownerUserIds = SiteSupport.Owners(s),
        note = s.Note,
        endReason = s.EndReason,
        workflowInstanceId = s.WorkflowInstanceId,
        inForceToday = SiteRules.InForce(SiteSupport.State(s), today, now),
        boundaries,
        createdBy = s.CreatedBy,
        rowVersion = s.RowVersion,
    };

    internal static object FenceBody(GeoFence f, GeoShape shape, bool inForce, DateOnly today) => new
    {
        id = f.Id,
        siteId = f.SiteId,
        fenceNo = f.FenceNo,
        versionNo = f.VersionNo,
        geometry = FenceGeometry.Body(shape),
        label = f.Label,
        source = f.Source,
        validFrom = f.ValidFrom,
        validTo = f.ValidTo,
        withdrawn = f.WithdrawnAt is not null,
        inForce,
        canWithdraw = f.WithdrawnAt is null && f.ValidFrom > today,
        rowVersion = f.RowVersion,
    };
}
