using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>One person's sites on a day, with the applicability rows that decided (for the preview and the explanation).</summary>
internal sealed record ResolvedPerson(Guid EmploymentId, SiteResolution Resolution, IReadOnlyList<ApplicabilityMatch> Matches);

/// <summary>
/// Who a site applies to (slice S1.64a Build item 3; FR-HRM-ATT-27, -28): the applicability rows in force on the day are matched against each person's attributes on that
/// day with the policy framework's rule language (<see cref="PolicyRules"/>; a row naming an employment matches only that person), the roster's site of the day is read
/// from the published roster line, and <see cref="SiteRules.Resolve"/> decides. Only sites in force on the day count. Reads under no permission of the caller: the
/// services decide what may be shown. The answer for a day never depends on a change made later: rows, sites and fences are read as they were in force that day.
/// </summary>
internal sealed class SiteResolver(HrmDbContext db, IOrgStructure org, IFieldEncryptorProvider keys) : IAttendanceSites
{
    private static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    public async Task<EmployeeSites?> SitesOfAsync(Guid employmentId, DateOnly day, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var who = await PolicyAttributeReader.OneAsync(db, employmentId, day, cancellationToken).ConfigureAwait(false);
        if (who is null)
        {
            return null;
        }

        var person = (await ResolveAsync(who.CompanyId, [who], day, at, cancellationToken).ConfigureAwait(false)).Single();
        var siteIds = new List<(Guid Site, string Role)>();
        if (person.Resolution.PrimarySiteId is { } primary)
        {
            siteIds.Add((primary, person.Resolution.RosterSiteId == primary ? SiteRoles.Roster : SiteRoles.Primary));
        }

        siteIds.AddRange(person.Resolution.SecondarySiteIds.Select(s => (s, SiteRoles.Secondary)));
        if (siteIds.Count == 0)
        {
            return new EmployeeSites(employmentId, day, []);
        }

        var ids = siteIds.Select(s => s.Site).ToList();
        var sites = await db.Set<AttendanceSite>().AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, cancellationToken).ConfigureAwait(false);
        var fences = await db.Set<GeoFence>().AsNoTracking().Where(f => ids.Contains(f.SiteId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var answer = new List<EmployeeSite>();
        foreach (var (siteId, role) in siteIds)
        {
            var site = sites[siteId];
            var mine = fences.Where(f => f.SiteId == siteId).ToList();
            var inForce = SiteRules.InForce(mine.Select(SiteSupport.Version), day).Select(v => mine.First(f => f.Id == v.Id))
                .Select(f => new SiteFence(f.Id, f.FenceNo, f.VersionNo, f.ValidFrom, FenceGeometry.Open(f, enc))).ToList();
            answer.Add(new EmployeeSite(site.Id, site.LocationId, site.Kind, role, site.Temporary, site.ExpiresAt, inForce));
        }

        return new EmployeeSites(employmentId, day, answer);
    }

    /// <summary>The current employments of a company resolved on the day (the preview of a site's people).</summary>
    public async Task<IReadOnlyList<ResolvedPerson>> CompanyAsync(Guid companyId, DateOnly day, DateTimeOffset at, CancellationToken ct)
    {
        var people = await PolicyAttributeReader.CompanyAsync(db, companyId, Current, day, ct).ConfigureAwait(false);
        return await ResolveAsync(companyId, [.. people.Where(p => p.Employment.JoiningDate <= day).Select(p => p.Attributes)], day, at, ct).ConfigureAwait(false);
    }

    /// <summary>The people of a company a rule reaches on the day (the editor's preview before a row is saved).</summary>
    public async Task<IReadOnlyList<Guid>> MatchingAsync(Guid companyId, PolicyRule rule, DateOnly day, CancellationToken ct)
    {
        var people = await PolicyAttributeReader.CompanyAsync(db, companyId, Current, day, ct).ConfigureAwait(false);
        var subtrees = await org.SubtreesAsync([.. PolicyRules.SubtreeRoots(rule)], day, ct).ConfigureAwait(false);
        return [.. people.Where(p => p.Employment.JoiningDate <= day && p.Attributes.HasAssignment && PolicyRules.Evaluate(rule, p.Attributes, subtrees).Met).Select(p => p.Employment.Id)];
    }

    private async Task<List<ResolvedPerson>> ResolveAsync(Guid companyId, IReadOnlyList<PolicyAttributes> people, DateOnly day, DateTimeOffset at, CancellationToken ct)
    {
        var rows = await db.Set<SiteApplicability>().AsNoTracking()
            .Where(r => r.CompanyId == companyId && r.ValidFrom <= day && (r.ValidTo == null || r.ValidTo > day)).ToListAsync(ct).ConfigureAwait(false);
        var ids = people.Select(p => p.EmploymentId).ToList();
        var roster = ids.Count == 0 ? [] : await db.Set<RosterLine>().AsNoTracking()
            .Where(l => l.CompanyId == companyId && l.WorkDate == day && l.RosterStatus == "published" && l.SiteId != null && ids.Contains(l.EmploymentId))
            .Select(l => new { l.EmploymentId, l.SiteId }).ToListAsync(ct).ConfigureAwait(false);
        var rosterOf = roster.GroupBy(r => r.EmploymentId).ToDictionary(g => g.Key, g => g.First().SiteId);
        var siteIds = rows.Select(r => r.SiteId).Concat(roster.Select(r => r.SiteId!.Value)).Distinct().ToList();
        var sites = siteIds.Count == 0 ? [] : await db.Set<AttendanceSite>().AsNoTracking().Where(s => siteIds.Contains(s.Id)).ToListAsync(ct).ConfigureAwait(false);
        var inForce = sites.Where(s => SiteRules.InForce(SiteSupport.State(s), day, at)).Select(s => s.Id).ToHashSet();

        var rules = new List<(SiteApplicability Row, PolicyRule? Rule)>();
        foreach (var row in rows)
        {
            if (row.EmploymentId is not null)
            {
                rules.Add((row, null));
            }
            else if (row.Rule is not null && PolicyRules.Parse(row.Rule.RootElement, PolicyRules.Attributes).Rule is { } rule)
            {
                rules.Add((row, rule));
            }
        }

        var roots = rules.Where(r => r.Rule is not null).SelectMany(r => PolicyRules.SubtreeRoots(r.Rule!)).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, day, ct).ConfigureAwait(false);
        var answer = new List<ResolvedPerson>();
        foreach (var who in people)
        {
            var matches = new List<ApplicabilityMatch>();
            foreach (var (row, rule) in rules)
            {
                var met = rule is null ? row.EmploymentId == who.EmploymentId : who.HasAssignment && PolicyRules.Evaluate(rule, who, subtrees).Met;
                if (met)
                {
                    matches.Add(new ApplicabilityMatch(row.Id, row.SiteId, row.Kind, row.Precedence, rule is null, row.ValidFrom));
                }
            }

            answer.Add(new ResolvedPerson(who.EmploymentId, SiteRules.Resolve(matches, rosterOf.GetValueOrDefault(who.EmploymentId), inForce), matches));
        }

        return answer;
    }
}
