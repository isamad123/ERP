using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>
/// Who an attendance site applies to (slice S1.64a Build items 3 and 5; FR-HRM-ATT-27, -28, -31, -33). A row names a rule of the policy framework (location, branch,
/// grade, employee type, unit with or without its sub-units, a custom field) or one employment, primary or secondary, with a precedence and dates; what a row says
/// never changes (a change ends it and adds another; a row that has not started may be removed), so a past answer stays as it was (ATT-30). The previews list the
/// people a rule or site reaches: only employments the caller reads, each name shaped by the caller's field rules and access-logged (R-533, R-601).
/// </summary>
internal sealed class SiteApplicabilityService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    SiteResolver resolver,
    EmploymentApplier applier) : ISiteApplicabilityService
{
    /// <summary>The most people a preview names (the total is always given).</summary>
    public const int Shown = 200;

    private static readonly string[] Kinds = [SiteRoles.Primary, SiteRoles.Secondary];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> AddAsync(Guid siteId, ApplicabilityWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.Kind is null || !Kinds.Contains(write.Kind))
        {
            errors["kind"] = [SiteErrors.Required];
        }

        var hasRule = write.Rule is { ValueKind: JsonValueKind.Object };
        if (hasRule == (write.EmploymentId is not null))
        {
            errors["rule"] = [SiteRules.ApplicabilityTarget];
        }

        PolicyRule? rule = null;
        if (hasRule)
        {
            var (parsed, error) = PolicyRules.Parse(write.Rule!.Value, PolicyRules.Attributes);
            if (error is not null)
            {
                errors["rule"] = [error];
            }

            rule = parsed;
        }

        if (write.Precedence is not { } precedence || precedence is < 1 or > 1000)
        {
            errors["precedence"] = [write.Precedence is null ? SiteErrors.Required : SiteRules.ApplicabilityTarget];
        }

        if (write.ValidFrom is null)
        {
            errors["validFrom"] = [SiteErrors.Required];
        }
        else if (write.ValidTo is { } to && to <= write.ValidFrom)
        {
            errors["validTo"] = [SiteRules.ToBeforeFrom];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var site = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            var row = new SiteApplicability
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = site?.CompanyId ?? Guid.Empty,
                SiteId = siteId,
                Kind = write.Kind!,
                Rule = hasRule ? JsonDocument.Parse(write.Rule!.Value.GetRawText()) : null,
                EmploymentId = write.EmploymentId,
                Precedence = write.Precedence!.Value,
                ValidFrom = write.ValidFrom!.Value,
                ValidTo = write.ValidTo,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            if (site is null || !await scope.AllowsAsync(row, SiteApplicabilityAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            var today = await applier.TodayAsync(site.CompanyId, now, cancellationToken).ConfigureAwait(false);
            if (site.Status == SiteStatuses.Archived || (site.Status == SiteStatuses.Inactive && site.EffectiveTo is { } end && end <= today))
            {
                return PeopleResult.Conflict(SiteRules.SiteClosed);
            }

            if (row.ValidFrom < today)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [SiteRules.FromInPast] });
            }

            if (rule is not null && await UnknownIdsAsync(db, org, rule, site.CompanyId, cancellationToken).ConfigureAwait(false) is { } unknown)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["rule"] = [unknown] });
            }

            if (write.EmploymentId is { } employment
                && !await db.Set<Employment>().AnyAsync(e => e.Id == employment && e.CompanyId == site.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [SiteRules.EmployeeUnknown] });
            }

            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: Body(row, today));
        }, SiteSupport.Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> EndAsync(Guid rowId, ApplicabilityAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.ValidTo is not { } to)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [SiteErrors.Required] });
        }

        return await ChangeAsync(rowId, action.RowVersion, async (row, today) =>
        {
            if (to < today)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [SiteRules.FromInPast] });
            }

            if (to <= row.ValidFrom)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [SiteRules.ToBeforeFrom] });
            }

            if (row.ValidTo is { } end && end <= today)
            {
                return PeopleResult.Conflict(SiteRules.ApplicabilityEnded);
            }

            row.ValidTo = to;
            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row, today));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RemoveAsync(Guid rowId, ApplicabilityAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        return await ChangeAsync(rowId, action.RowVersion, async (row, today) =>
        {
            if (row.ValidFrom <= today)
            {
                return PeopleResult.Conflict(SiteRules.ApplicabilityStarted); // a row that may have decided something is ended, never removed
            }

            db.Remove(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.NoContent);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PreviewAsync(ApplicabilityPreview preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (preview.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [SiteErrors.Required] });
        }

        if (!await scope.AllowsAsync(new SiteApplicability { CompanyId = company }, SiteApplicabilityAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        if (preview.Rule is not { ValueKind: JsonValueKind.Object } json)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["rule"] = [SiteErrors.Required] });
        }

        var (rule, error) = PolicyRules.Parse(json, PolicyRules.Attributes);
        if (error is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["rule"] = [error] });
        }

        var day = preview.AsOf ?? await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var ids = await resolver.MatchingAsync(company, rule!, day, cancellationToken).ConfigureAwait(false);
        var (people, hidden) = await PeopleAsync([.. ids.Select(i => (i, (string?)null))], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { asOf = day, total = ids.Count, notShown = hidden, people });
    }

    public async Task<PeopleResult> EmployeesAsync(Guid siteId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var site = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, cancellationToken).ConfigureAwait(false);
        if (site is null || !await scope.AllowsAsync(new SiteApplicability { CompanyId = site.CompanyId }, SiteApplicabilityAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var day = asOf ?? await applier.TodayAsync(site.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var resolved = await resolver.CompanyAsync(site.CompanyId, day, day == await applier.TodayAsync(site.CompanyId, now, cancellationToken).ConfigureAwait(false) ? now : await DayEndAsync(site.CompanyId, day, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var reached = resolved.Select(p => (p.EmploymentId, Role: p.Resolution.PrimarySiteId == siteId ? (p.Resolution.RosterSiteId == siteId ? SiteRoles.Roster : SiteRoles.Primary)
                : p.Resolution.SecondarySiteIds.Contains(siteId) ? SiteRoles.Secondary : null))
            .Where(p => p.Role is not null).ToList();
        var (people, hidden) = await PeopleAsync([.. reached.Select(r => (r.EmploymentId, r.Role))], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            asOf = day,
            total = reached.Count,
            primary = reached.Count(r => r.Role is SiteRoles.Primary or SiteRoles.Roster),
            secondary = reached.Count(r => r.Role == SiteRoles.Secondary),
            notShown = hidden,
            people,
        });
    }

    public async Task<PeopleResult> SitesOfAsync(Guid employmentId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityRead, cancellationToken).ConfigureAwait(false)
            || !await SiteSupport.HasAsync(permissions, EmploymentAccess.Scope.Resource + ".read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, SitePermissions.ApplicabilityRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var day = asOf ?? today;
        var sites = await resolver.SitesOfAsync(employmentId, day, day == today ? now : await DayEndAsync(employment.CompanyId, day, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var list = sites?.Sites ?? [];
        var locations = list.Count == 0 ? [] : (await org.FindAsync(OrgRecordKind.Location, [.. list.Select(s => s.LocationId).Distinct()], cancellationToken).ConfigureAwait(false)).ToDictionary(l => l.Id);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            asOf = day,
            sites = list.Select(s => new
            {
                siteId = s.SiteId,
                role = s.Role,
                kind = s.Kind,
                locationId = s.LocationId,
                locationCode = locations.GetValueOrDefault(s.LocationId)?.Code,
                locationName = locations.GetValueOrDefault(s.LocationId)?.Name,
                temporary = s.Temporary,
                expiresAt = s.ExpiresAt,
                boundaries = s.Fences.Select(f => new { fenceId = f.FenceId, fenceNo = f.FenceNo, versionNo = f.VersionNo, shape = f.Shape.Kind, validFrom = f.ValidFrom }),
            }),
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The last instant of a company day that is not today, in the company's time zone (a temporary site's expiry is compared with it; review S1.64 L3).</summary>
    private async Task<DateTimeOffset> DayEndAsync(Guid companyId, DateOnly day, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(companyId, ct).ConfigureAwait(false);
        var local = day.ToDateTime(new TimeOnly(23, 59, 59));
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private async Task<PeopleResult> ChangeAsync(Guid rowId, long? rowVersion, Func<SiteApplicability, DateOnly, Task<PeopleResult>> change, CancellationToken ct)
    {
        if (!await SiteSupport.HasAsync(permissions, SitePermissions.ApplicabilityManage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (rowVersion is null)
        {
            return PeopleResult.Invalid(SiteErrors.RowVersionRequired);
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var probe = await db.Set<SiteApplicability>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == rowId, ct).ConfigureAwait(false);
            if (probe is null || !await scope.AllowsAsync(probe, SiteApplicabilityAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            await SiteSupport.LockSiteAsync(db, probe.SiteId, ct).ConfigureAwait(false);
            var row = await db.Set<SiteApplicability>().FirstAsync(r => r.Id == rowId, ct).ConfigureAwait(false);
            if (row.RowVersion != rowVersion)
            {
                return PeopleResult.Conflict(SiteErrors.Concurrency);
            }

            var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            return await change(row, today).ConfigureAwait(false);
        }, SiteSupport.Refusal, ct).ConfigureAwait(false);
    }

    /// <summary>The first id a rule names that is not a record of the company (units, branches, locations; grades of HR), as an error key; null when all are.</summary>
    internal static async Task<string?> UnknownIdsAsync(HrmDbContext db, IOrgStructure org, PolicyRule rule, Guid companyId, CancellationToken ct)
    {
        foreach (var (attribute, kind) in new[] { (PolicyRules.Unit, OrgRecordKind.OrgUnit), (PolicyRules.Branch, OrgRecordKind.Branch), (PolicyRules.Location, OrgRecordKind.Location) })
        {
            var ids = PolicyRules.Ids(rule, attribute).Distinct().ToList();
            if (ids.Count > 0 && (await org.FindAsync(kind, ids, ct).ConfigureAwait(false)).Count(r => r.CompanyId == companyId) != ids.Count)
            {
                return PolicyRules.ValueShape;
            }
        }

        var grades = PolicyRules.Ids(rule, PolicyRules.Grade).Distinct().ToList();
        return grades.Count > 0 && await db.Set<Grade>().CountAsync(g => grades.Contains(g.Id) && g.CompanyId == companyId, ct).ConfigureAwait(false) != grades.Count
            ? PolicyRules.ValueShape
            : null;
    }

    /// <summary>The people of the list the caller reads (employments in their read scope), at most <see cref="Shown"/>, names shaped and logged; and how many were left out.</summary>
    private async Task<(List<object> People, int NotShown)> PeopleAsync(IReadOnlyList<(Guid EmploymentId, string? Role)> list, CancellationToken ct)
    {
        if (list.Count == 0 || !await SiteSupport.HasAsync(permissions, EmploymentAccess.Scope.Resource + ".read", ct).ConfigureAwait(false))
        {
            return ([], list.Count);
        }

        var ids = list.Select(l => l.EmploymentId).ToList();
        var query = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)), EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var readable = await query.OrderBy(e => e.EmployeeNo).Take(Shown).ToListAsync(ct).ConfigureAwait(false);
        var visibleCount = await query.CountAsync(ct).ConfigureAwait(false);
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var data = new StrengthData(db, scope, fields, org, accessLog);
        var cards = await data.CardsAsync([.. readable.Select(e => e.PersonId)], shown, ct).ConfigureAwait(false);
        await data.LogShownAsync(shown, "view", readable.Count, ct).ConfigureAwait(false);
        var roles = list.ToDictionary(l => l.EmploymentId, l => l.Role);
        var people = readable.Select(e => (object)new
        {
            employmentId = e.Id,
            employeeNo = e.EmployeeNo,
            name = cards.GetValueOrDefault(e.PersonId)?.Name,
            role = roles.GetValueOrDefault(e.Id),
        }).ToList();
        return (people, list.Count - Math.Min(visibleCount, Shown) );
    }

    internal static object Body(SiteApplicability r, DateOnly today) => new
    {
        id = r.Id,
        siteId = r.SiteId,
        companyId = r.CompanyId,
        kind = r.Kind,
        rule = r.Rule?.RootElement,
        employmentId = r.EmploymentId,
        precedence = r.Precedence,
        validFrom = r.ValidFrom,
        validTo = r.ValidTo,
        inForce = SiteRules.RowInForce(r.ValidFrom, r.ValidTo, today),
        canRemove = r.ValidFrom > today,
        rowVersion = r.RowVersion,
    };
}
