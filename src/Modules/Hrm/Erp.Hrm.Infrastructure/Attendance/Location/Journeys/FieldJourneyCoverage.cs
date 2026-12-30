using System.Text.Json;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// Whom a field journey assignment covers on a day (slice S1.81a; CR-199 Part A, R-1915 to R-1917, R-1919). The job <c>hrm.field_journey_days</c> writes down who is covered when a day
/// begins, and a recorded day is answered from that record alone: people's details are kept as they are now, and a backdated event rewrites the dated ones, so working a past day out again
/// would open or close it (review S1.81 M1, R-1993). A past day without a record is answered by the named employees only, whom no detail decides; a rule or a unit covers nobody on it.
/// Reads under no permission of the caller; the services decide what may be shown. A rule or a unit one person made alone covers newcomers only while everybody its maker has assigned is no more than
/// one person may assign (X1, R-3335).
/// </summary>
internal sealed class FieldJourneyCoverage(HrmDbContext db, IOrgStructure org, AttendanceSettingReader settings)
{
    /// <summary>The employments an assignment may name or match when it is made.</summary>
    public static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    /// <summary>The employments whose journeys may be looked at: also people who have left since.</summary>
    public static readonly string[] Shown = ["pre_joining", "active", "on_notice", "separated"];

    private static readonly IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> NoSubtrees = new Dictionary<Guid, IReadOnlySet<Guid>>();

    private readonly Dictionary<(Guid Company, DateOnly Day), Dictionary<Guid, PolicyAttributes>> _details = [];

    /// <summary>The days of a range on which an assignment covers the person; <paramref name="today"/> is the company's.</summary>
    public async Task<HashSet<DateOnly>> DaysAsync(Employment person, DateOnly from, DateOnly to, DateOnly today, CancellationToken ct) =>
        [.. (await CoveringAsync(person, from, to, today, ct).ConfigureAwait(false)).Keys];

    /// <summary>Whether an assignment covers the person on a day, and the day after the last day of the versions that do (empty: no end is set).</summary>
    public async Task<(bool Covered, DateOnly? Until)> OnAsync(Employment person, DateOnly day, DateOnly today, CancellationToken ct)
    {
        return (await CoveringAsync(person, day, day, today, ct).ConfigureAwait(false)).TryGetValue(day, out var covering)
            ? (true, covering.Exists(v => v.To is null) ? null : covering.Max(v => v.To)) : (false, null);
    }

    /// <summary>The employments of a company an assignment covers on a day.</summary>
    public async Task<IReadOnlyList<Guid>> PeopleAsync(Guid companyId, DateOnly day, DateOnly today, CancellationToken ct)
    {
        var recorded = await db.Set<FieldJourneyDay>().AsNoTracking().Where(d => d.CompanyId == companyId && d.WorkDate == day).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (recorded is { } record)
        {
            return await db.Set<FieldJourneyDayPeople>().AsNoTracking().Where(p => p.CompanyId == companyId && p.DayId == record).Select(p => p.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        }

        return [.. (await PairsAsync(companyId, day, today, ct).ConfigureAwait(false)).Select(p => p.Employment).Distinct()];
    }

    /// <summary>Who is covered on a day by which version, worked out now: what the job writes down for the day just begun.</summary>
    public async Task<List<(Guid Employment, Guid Version)>> PairsAsync(Guid companyId, DateOnly day, DateOnly today, CancellationToken ct)
    {
        var versions = Answerable(await VersionsAsync(companyId, day, day, ct).ConfigureAwait(false), day, today);
        var pairs = new List<(Guid, Guid)>();
        foreach (var version in versions)
        {
            var people = await MatchAsync(companyId, version, Shown, day, FieldJourneyRules.Covers, ct).ConfigureAwait(false);
            var waiting = await WaitingAsync(companyId, version, people, day, ct).ConfigureAwait(false);
            pairs.AddRange(people.Where(p => !waiting.Contains(p.Id)).Select(p => (p.Id, version.Id)));
        }

        return pairs;
    }

    /// <summary>The covered days of a range with the versions that cover the person: from the record where the day has one, else worked out as far as nothing later can change it.</summary>
    private async Task<Dictionary<DateOnly, List<FieldJourneyVersion>>> CoveringAsync(Employment person, DateOnly from, DateOnly to, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var covering = new Dictionary<DateOnly, List<FieldJourneyVersion>>();
        var versions = await VersionsAsync(person.CompanyId, from, to, ct).ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return covering;
        }

        var recorded = await db.Set<FieldJourneyDay>().AsNoTracking().Where(d => d.CompanyId == person.CompanyId && d.WorkDate >= from && d.WorkDate <= to)
            .Select(d => new { d.WorkDate, Versions = db.Set<FieldJourneyDayPeople>().Where(p => p.DayId == d.Id && p.EmploymentId == person.Id).Select(p => p.JourneyId).ToList() })
            .ToDictionaryAsync(d => d.WorkDate, d => d.Versions, ct).ConfigureAwait(false);
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (recorded.TryGetValue(day, out var ids))
            {
                if (ids.Count > 0)
                {
                    covering[day] = versions.FindAll(v => ids.Contains(v.Id));
                }

                continue;
            }

            var open = Answerable(versions.FindAll(v => FieldJourneyRules.InForce(v, day)), day, today);
            var who = open.Exists(v => v.Rule is not null) ? await PolicyAttributeReader.OneAsync(db, person.Id, day, ct).ConfigureAwait(false) : null;
            var subtrees = await SubtreesAsync(open, day, ct).ConfigureAwait(false);
            var made = await OwnEmployment.OfUsersAsync(db, open.SelectMany(v => new Guid?[] { v.Maker, v.Approver }), ct).ConfigureAwait(false);
            var found = open.FindAll(v => FieldJourneyRules.Covers(v, who ?? NoDetails(person.Id, person.CompanyId), Signer(made, person.Id, person.UserRef, v), subtrees));
            foreach (var version in found.Where(FieldJourneyRules.MadeAlone).ToList())
            {
                if ((await WaitingAsync(person.CompanyId, version, [(person.Id, person.UserRef)], day, ct).ConfigureAwait(false)).Count > 0)
                {
                    found.Remove(version);
                }
            }

            if (found.Count > 0)
            {
                covering[day] = found;
            }
        }

        return covering;
    }

    /// <summary>The versions a day without a record can be answered from: a rule or a unit only for today and later, named employees always (R-1993).</summary>
    private static List<FieldJourneyVersion> Answerable(List<FieldJourneyVersion> versions, DateOnly day, DateOnly today) => versions.FindAll(v => v.Rule is null || day >= today);

    /// <summary>Everybody a version would name on a day, its maker included, with their users (the count, and the check that nobody assigns or approves themselves).</summary>
    public Task<List<(Guid Id, Guid? User)>> NamedAsync(Guid companyId, FieldJourneyVersion version, DateOnly day, CancellationToken ct) =>
        MatchAsync(companyId, version, Current, day, (v, who, _, subtrees) => FieldJourneyRules.Names(v, who, subtrees), ct);

    /// <summary>
    /// Everybody the assignments one person made name, started or planned, approved ones too, each once (X1, R-3334): as they stand on <paramref name="day"/>, a planned one on its first day.
    /// <paramref name="except"/> is the assignment being changed, which counts as it will be.
    /// </summary>
    public async Task<HashSet<Guid>> AssignedByAsync(Guid companyId, Guid maker, DateOnly day, Guid? except, CancellationToken ct)
    {
        var rows = await db.Set<FieldJourney>().AsNoTracking()
            .Where(j => j.CompanyId == companyId && j.CreatedBy == maker && j.WithdrawnAt == null && (j.ValidTo == null || j.ValidTo > day) && (except == null || j.SeriesId != except)).ToListAsync(ct).ConfigureAwait(false);
        var people = new HashSet<Guid>();
        foreach (var version in await ReadAsync(rows, ct).ConfigureAwait(false))
        {
            people.UnionWith((await NamedAsync(companyId, version, version.From > day ? version.From : day, ct).ConfigureAwait(false)).Select(p => p.Id));
        }

        return people;
    }

    /// <summary>The ones among the people a version names who wait for a second person's approval (X1, R-3335).</summary>
    public async Task<HashSet<Guid>> WaitingAsync(Guid companyId, FieldJourneyVersion version, IReadOnlyCollection<(Guid Id, Guid? User)> people, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        var newcomers = FieldJourneyRules.MadeAlone(version) ? people.Select(p => p.Id).Where(p => !version.Members.Contains(p)).ToHashSet() : [];
        return newcomers.Count > 0 && FieldJourneyRules.NeedsSecondPerson((await AssignedByAsync(companyId, version.Maker, day, null, ct).ConfigureAwait(false)).Count,
            await settings.IntAsync(HrmSettingKeys.HrmAttJourneyApprovalAbove, companyId, 0, ct).ConfigureAwait(false)) ? newcomers : [];
    }

    private async Task<List<(Guid Id, Guid? User)>> MatchAsync(Guid companyId, FieldJourneyVersion version, string[] statuses, DateOnly day,
        Func<FieldJourneyVersion, PolicyAttributes, Guid?, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>, bool> matches, CancellationToken ct, DateTimeOffset? known = null)
    {
        var people = db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && statuses.Contains(e.Status) && e.JoiningDate <= day && (known == null || e.CreatedAt <= known));
        if (version.Rule is null)
        {
            var named = version.Members.ToList();
            people = people.Where(e => named.Contains(e.Id));
        }

        var rows = await people.Select(e => new { e.Id, e.UserRef }).ToListAsync(ct).ConfigureAwait(false);
        var attributes = version.Rule is not null ? await DetailsAsync(companyId, day, ct).ConfigureAwait(false) : [];
        var subtrees = await SubtreesAsync([version], day, ct).ConfigureAwait(false);
        var made = await OwnEmployment.OfUsersAsync(db, [version.Maker, version.Approver], ct).ConfigureAwait(false);
        return [.. rows.Select(r => (r.Id, User: Signer(made, r.Id, r.UserRef, version))).Where(r => matches(version, attributes.GetValueOrDefault(r.Id) ?? NoDetails(r.Id, companyId), r.User, subtrees))];
    }

    /// <summary>The sign-in by which the person of an employment made or approved the version, whatever employment of theirs carries it; else the employment's own (X4, R-3892).</summary>
    private static Guid? Signer(ILookup<Guid, Guid> made, Guid employmentId, Guid? user, FieldJourneyVersion version) =>
        made[employmentId].Where(u => u == version.Maker || u == version.Approver).Select(u => (Guid?)u).FirstOrDefault() ?? user;

    /// <summary>The details of everybody of a company on a day, read once by one instance.</summary>
    private async Task<Dictionary<Guid, PolicyAttributes>> DetailsAsync(Guid companyId, DateOnly day, CancellationToken ct)
    {
        if (!_details.TryGetValue((companyId, day), out var details))
        {
            _details[(companyId, day)] = details = await PolicyAttributeReader.CompanyAttributesAsync(db, companyId, Shown, day, ct).ConfigureAwait(false);
        }

        return details;
    }

    private static PolicyAttributes NoDetails(Guid employment, Guid company) => new(employment, company, string.Empty, string.Empty, false, null, null, null, null, default, null);

    private async Task<List<FieldJourneyVersion>> VersionsAsync(Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await db.Set<FieldJourney>().AsNoTracking()
            .Where(j => j.CompanyId == companyId && j.WithdrawnAt == null && j.ValidFrom <= to && (j.ValidTo == null || j.ValidTo > from)).ToListAsync(ct).ConfigureAwait(false);
        return await ReadAsync(rows, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stored versions as the rules read them, with the people they name or that were counted when they were made. A rule or a unit made alone before these were kept (R-3335) has none stored: its
    /// first people are those it names on its first day, until the daily record has written them down (<see cref="KeepFirstAsync"/>, R-3337).
    /// </summary>
    public async Task<List<FieldJourneyVersion>> ReadAsync(IReadOnlyCollection<FieldJourney> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = rows.Select(r => r.Id).ToList();
        var members = ids.Count == 0 ? [] : await db.Set<FieldJourneyMember>().AsNoTracking().Where(m => ids.Contains(m.JourneyId)).Select(m => new { m.JourneyId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        var byVersion = members.ToLookup(m => m.JourneyId, m => m.EmploymentId);
        var versions = new List<FieldJourneyVersion>();
        foreach (var row in rows)
        {
            var rule = RuleOf(row.TargetKind, row.Rule, row.OrgUnitId, row.IncludeSubUnits);
            if (row.TargetKind == FieldJourneyTargets.Employees || rule is not null) // a stored rule that no longer reads covers nobody
            {
                var version = new FieldJourneyVersion(row.Id, rule, byVersion[row.Id].ToHashSet(), row.ValidFrom, row.ValidTo, false, row.CreatedBy, row.ApprovedBy);
                versions.Add(FieldJourneyRules.MadeAlone(version) && version.Members.Count == 0
                    ? version with { Members = (await MatchAsync(row.CompanyId, version, Shown, version.From, (v, who, _, subtrees) => FieldJourneyRules.Names(v, who, subtrees), ct, row.CreatedAt).ConfigureAwait(false)).Select(p => p.Id).ToHashSet() } : version);
            }
        }

        return versions;
    }

    /// <summary>Writes down the first people of the versions that have none stored (R-3337).</summary>
    public async Task KeepFirstAsync(IReadOnlyCollection<FieldJourney> rows, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = rows.Select(r => r.Id).ToList();
        var kept = (await db.Set<FieldJourneyMember>().Where(m => ids.Contains(m.JourneyId)).Select(m => m.JourneyId).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        foreach (var version in await ReadAsync([.. rows.Where(r => !kept.Contains(r.Id))], ct).ConfigureAwait(false))
        {
            var company = rows.First(r => r.Id == version.Id).CompanyId;
            db.AddRange(version.Members.Select(e => new FieldJourneyMember { Id = Guid.CreateVersion7(now), CompanyId = company, JourneyId = version.Id, EmploymentId = e, CreatedAt = now, CreatedBy = actor }));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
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
