using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// Whom a field journey assignment covers on a day (slice S1.81a; CR-199 Part A, R-1915 to R-1917, R-1919): the versions in force that day, matched on the person's own details of that
/// day, so a later change of the assignment or of the person never changes a past day. Reads under no permission of the caller; the services decide what may be shown.
/// </summary>
internal sealed class FieldJourneyCoverage(HrmDbContext db, IOrgStructure org)
{
    /// <summary>The employments an assignment may name or match when it is made.</summary>
    public static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    /// <summary>The employments whose journeys may be looked at: also people who have left since.</summary>
    public static readonly string[] Shown = ["pre_joining", "active", "on_notice", "separated"];

    private static readonly IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> NoSubtrees = new Dictionary<Guid, IReadOnlySet<Guid>>();

    /// <summary>The days of a range on which an assignment covers the person.</summary>
    public async Task<HashSet<DateOnly>> DaysAsync(Employment person, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var versions = await VersionsAsync(person.CompanyId, from, to, ct).ConfigureAwait(false);
        var days = new HashSet<DateOnly>();
        for (var day = from; versions.Count > 0 && day <= to; day = day.AddDays(1))
        {
            var inForce = versions.Where(v => FieldJourneyRules.InForce(v, day)).ToList();
            if (inForce.Count == 0)
            {
                continue;
            }

            if (inForce.Any(v => v.Rule is null && v.Members.Contains(person.Id) && v.Maker != person.UserRef && v.Approver != person.UserRef))
            {
                days.Add(day);
                continue;
            }

            inForce.RemoveAll(v => v.Rule is null);
            if (inForce.Count > 0 && await PolicyAttributeReader.OneAsync(db, person.Id, day, ct).ConfigureAwait(false) is { } who)
            {
                var subtrees = await SubtreesAsync(inForce, day, ct).ConfigureAwait(false);
                if (inForce.Any(v => FieldJourneyRules.Covers(v, who, person.UserRef, subtrees)))
                {
                    days.Add(day);
                }
            }
        }

        return days;
    }

    /// <summary>Whether an assignment covers the person on a day, and the day after the last day of the versions that do (empty: no end is set).</summary>
    public async Task<(bool Covered, DateOnly? Until)> OnAsync(Employment person, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var versions = (await VersionsAsync(person.CompanyId, day, day, ct).ConfigureAwait(false)).ToList();
        if (versions.Count == 0 || await PolicyAttributeReader.OneAsync(db, person.Id, day, ct).ConfigureAwait(false) is not { } who)
        {
            return (false, null);
        }

        var subtrees = await SubtreesAsync(versions, day, ct).ConfigureAwait(false);
        var covering = versions.Where(v => FieldJourneyRules.Covers(v, who, person.UserRef, subtrees)).ToList();
        return covering.Count == 0 ? (false, null) : (true, covering.Exists(v => v.To is null) ? null : covering.Max(v => v.To));
    }

    /// <summary>The employments of a company an assignment covers on a day.</summary>
    public async Task<IReadOnlyList<Guid>> PeopleAsync(Guid companyId, DateOnly day, CancellationToken ct)
    {
        var versions = await VersionsAsync(companyId, day, day, ct).ConfigureAwait(false);
        return versions.Count == 0 ? [] : [.. (await MatchAsync(companyId, versions, Shown, day, FieldJourneyRules.Covers, ct).ConfigureAwait(false)).Select(p => p.Id)];
    }

    /// <summary>Everybody a version would name on a day, its maker included, with their users (the count, and the check that nobody assigns or approves themselves).</summary>
    public Task<List<(Guid Id, Guid? User)>> NamedAsync(Guid companyId, FieldJourneyVersion version, DateOnly day, CancellationToken ct) =>
        MatchAsync(companyId, [version], Current, day, (v, who, _, subtrees) => FieldJourneyRules.Names(v, who, subtrees), ct);

    private async Task<List<(Guid Id, Guid? User)>> MatchAsync(Guid companyId, List<FieldJourneyVersion> versions, string[] statuses, DateOnly day,
        Func<FieldJourneyVersion, PolicyAttributes, Guid?, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>, bool> matches, CancellationToken ct)
    {
        var people = db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && statuses.Contains(e.Status) && e.JoiningDate <= day);
        if (versions.TrueForAll(v => v.Rule is null))
        {
            var named = versions.SelectMany(v => v.Members).Distinct().ToList();
            people = people.Where(e => named.Contains(e.Id));
        }

        var rows = await people.Select(e => new { e.Id, e.UserRef }).ToListAsync(ct).ConfigureAwait(false);
        var attributes = versions.Exists(v => v.Rule is not null) ? await PolicyAttributeReader.CompanyAttributesAsync(db, companyId, statuses, day, ct).ConfigureAwait(false) : [];
        var subtrees = await SubtreesAsync(versions, day, ct).ConfigureAwait(false);
        return [.. rows.Where(r => versions.Exists(v => matches(v, attributes.GetValueOrDefault(r.Id) ?? NoDetails(r.Id, companyId), r.UserRef, subtrees))).Select(r => (r.Id, r.UserRef))];
    }

    private static PolicyAttributes NoDetails(Guid employment, Guid company) => new(employment, company, string.Empty, string.Empty, false, null, null, null, null, default, null);

    private async Task<List<FieldJourneyVersion>> VersionsAsync(Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await db.Set<FieldJourney>().AsNoTracking()
            .Where(j => j.CompanyId == companyId && j.WithdrawnAt == null && j.ValidFrom <= to && (j.ValidTo == null || j.ValidTo > from)).ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Where(r => r.TargetKind == FieldJourneyTargets.Employees).Select(r => r.Id).ToList();
        var members = ids.Count == 0 ? [] : await db.Set<FieldJourneyMember>().AsNoTracking().Where(m => ids.Contains(m.JourneyId)).Select(m => new { m.JourneyId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        var byVersion = members.ToLookup(m => m.JourneyId, m => m.EmploymentId);
        var versions = new List<FieldJourneyVersion>();
        foreach (var row in rows)
        {
            var rule = RuleOf(row.TargetKind, row.Rule, row.OrgUnitId, row.IncludeSubUnits);
            if (row.TargetKind == FieldJourneyTargets.Employees || rule is not null) // a stored rule that no longer reads covers nobody
            {
                versions.Add(new FieldJourneyVersion(row.Id, rule, byVersion[row.Id].ToHashSet(), row.ValidFrom, row.ValidTo, false, row.CreatedBy, row.ApprovedBy));
            }
        }

        return versions;
    }

    public static PolicyRule? RuleOf(string kind, JsonDocument? rule, Guid? unit, bool subUnits) => kind switch
    {
        FieldJourneyTargets.Rule when rule is not null => PolicyRules.Parse(rule.RootElement, PolicyRules.Attributes).Rule,
        FieldJourneyTargets.Unit when unit is { } id => FieldJourneyRules.UnitRule(id, subUnits),
        _ => null,
    };

    private async Task<IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>> SubtreesAsync(List<FieldJourneyVersion> versions, DateOnly day, CancellationToken ct)
    {
        var roots = versions.Where(v => v.Rule is not null).SelectMany(v => PolicyRules.SubtreeRoots(v.Rule!)).Distinct().ToList();
        return roots.Count == 0 ? NoSubtrees : await org.SubtreesAsync(roots, day, ct).ConfigureAwait(false);
    }
}
