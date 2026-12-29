using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>The sealed form of a trail position (purpose <see cref="TrailNames.PositionPurpose"/>): JSON <c>{"lat": …, "lon": …}</c> at six decimals. Opened only for an answer or a distance.</summary>
internal static class TrailPositionCodec
{
    public static byte[] Seal(GeoPoint point, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(enc);
        return enc.Encrypt(Encoding.UTF8.GetBytes(new JsonObject { ["lat"] = point.Latitude, ["lon"] = point.Longitude }.ToJsonString()), TrailNames.PositionPurpose);
    }

    public static GeoPoint Open(byte[] sealedPosition, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(enc);
        using var doc = JsonDocument.Parse(enc.Decrypt(sealedPosition, TrailNames.PositionPurpose));
        return new GeoPoint(doc.RootElement.GetProperty("lat").GetDecimal(), doc.RootElement.GetProperty("lon").GetDecimal());
    }
}

/// <summary>Reads of the company's trail rules, notice and a person's answers, on the context given.</summary>
internal static class TrailRows
{
    /// <summary>The employments whose trails may be looked at: also people who have left since.</summary>
    public static readonly string[] Shown = ["pre_joining", "active", "on_notice", "separated"];

    /// <summary>The employments an assignment may name, and that may answer a notice.</summary>
    public static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    /// <summary>The employments that are recorded.</summary>
    public static readonly string[] Working = ["active", "on_notice"];

    public static Task<TrailPolicy?> PolicyAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        db.Set<TrailPolicy>().AsNoTracking().Where(p => p.CompanyId == companyId).OrderByDescending(p => p.VersionNo).FirstOrDefaultAsync(ct);

    /// <summary>The rules in force at a time (R-2150).</summary>
    public static Task<TrailPolicy?> PolicyAtAsync(HrmDbContext db, Guid companyId, DateTimeOffset at, CancellationToken ct) =>
        db.Set<TrailPolicy>().AsNoTracking().Where(p => p.CompanyId == companyId && p.CreatedAt <= at).OrderByDescending(p => p.VersionNo).FirstOrDefaultAsync(ct);

    /// <summary>Every time the company's rules asked everybody again: consent to an earlier notice ends there (R-1936, R-2150).</summary>
    public static Task<List<DateTimeOffset>> AskedAgainAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        db.Set<TrailPolicy>().AsNoTracking().Where(p => p.CompanyId == companyId).Select(p => p.NoticeAfter).Distinct().ToListAsync(ct);

    public static TrailRecording Recording(TrailPolicy p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new TrailRecording(p.SampleIntervalMinutes, p.MinMovementM, p.AccuracyCeilingM, p.MaxPointsPerDay, p.MaxMinutesPerDay, p.GraceMinutes, p.RetentionDays, p.DisplayDelayMinutes,
            p.BatteryFloorPercent, p.PauseAllowed, p.PausesPerDay, p.PauseMaxMinutes, p.ApprovalAbove);
    }

    /// <summary>The people the company's rules in force protect (R-1933).</summary>
    public static async Task<HashSet<Guid>> ProtectedAsync(HrmDbContext db, Guid? policyId, CancellationToken ct) =>
        policyId is null ? [] : [.. await db.Set<TrailProtectedMember>().AsNoTracking().Where(m => m.PolicyId == policyId).Select(m => m.EmploymentId).ToListAsync(ct).ConfigureAwait(false)];

    /// <summary>The notice versions ever published, with their time (the superseded ones too).</summary>
    public static async Task<List<(int Version, DateTimeOffset PublishedAt)>> NoticesAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        [.. (await db.Set<TrailNotice>().AsNoTracking().Where(n => n.CompanyId == companyId && n.PublishedAt != null).Select(n => new { n.VersionNo, n.PublishedAt }).Distinct().ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(n => n.VersionNo).Select(g => (g.Key, g.Min(n => n.PublishedAt!.Value)))];

    /// <summary>A person's answers in the order they were given.</summary>
    public static async Task<List<(int Version, string Decision, DateTimeOffset At)>> DecisionsAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        [.. (await db.Set<TrailAcknowledgement>().AsNoTracking().Where(a => a.EmploymentId == employmentId).OrderBy(a => a.DecidedAt).ThenBy(a => a.Id)
            .Select(a => new { a.VersionNo, a.Decision, a.DecidedAt }).ToListAsync(ct).ConfigureAwait(false)).Select(a => (a.VersionNo, a.Decision, a.DecidedAt))];

    /// <summary>The break punches of a person between two instants, those that count (no duplicate, no replaced punch).</summary>
    public static async Task<IReadOnlyList<TrailSpan>> BreaksAsync(HrmDbContext db, TrailSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var end = session.ClosedAt ?? session.MustCloseAt;
        var (first, last) = (session.SessionDate.AddDays(-1), DateOnly.FromDateTime(end.UtcDateTime).AddDays(1));
        var punches = await db.Set<AttendanceEvent>().AsNoTracking()
            .Where(e => e.EmploymentId == session.EmploymentId && e.EventDate >= first && e.EventDate <= last && !e.IsDuplicate && (e.Direction == "break_out" || e.Direction == "break_in")
                && e.EventAt >= session.OpenedAt && e.EventAt < end && !db.Set<AttendanceEvent>().Any(s => s.SupersedesEventId == e.Id))
            .Select(e => new { e.EventAt, e.Direction }).ToListAsync(ct).ConfigureAwait(false);
        return TrailRules.Breaks(punches.Select(p => (p.EventAt, p.Direction == "break_out")), end);
    }
}

/// <summary>Whether a company records at all (R-1935): the refusal's key, or the rules and the notice in force.</summary>
internal sealed record TrailCompany(string? Refusal, TrailPolicy? Policy, int? NoticeVersion)
{
    public bool Records => Refusal is null;
}

/// <summary>
/// The company's side of "may anything be recorded" (slice S1.81b, CR-199 section 5 item 1; R-1935): the licence, the switch, the record of the legal review, the company's rules and a notice
/// published after the last change that asks again. Asked when the switch is turned, at every check-in and again at every batch, so losing any one of them stops the recording. A moment in the past
/// (a check-in or a point the phone held) is also judged by the switch as it stood then (<see cref="OnAsync"/>, R-2150): what was captured while the company did not record is never stored.
/// </summary>
internal sealed class TrailGate(HrmDbContext db, ILicensedFeatures licences, AttendanceSettingReader settings, ISettingChanges changes)
{
    /// <summary>The stretches between two times in which the switch was on.</summary>
    public async Task<IReadOnlyList<TrailSpan>> OnAsync(Guid companyId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var values = new List<(DateTimeOffset, bool)>();
        foreach (var at in (await changes.ChangeTimesAsync(HrmSettingKeys.HrmTrailEnabled, companyId, from, to, ct).ConfigureAwait(false)).Prepend(from))
        {
            values.Add((at, await changes.ValueAtAsync(HrmSettingKeys.HrmTrailEnabled, companyId, at, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.True }));
        }

        return TrailRules.OnSpans(values);
    }

    /// <summary>Everything the switch needs before it may be on, without the switch itself.</summary>
    public async Task<TrailCompany> ReadyAsync(Guid companyId, CancellationToken ct)
    {
        if (!await licences.IsLicensedAsync(TrailNames.Entitlement, ct).ConfigureAwait(false))
        {
            return new TrailCompany(TrailErrors.NotLicensed, null, null);
        }

        if (string.IsNullOrWhiteSpace(await settings.TextAsync(HrmSettingKeys.HrmTrailLegalReviewBy, companyId, ct).ConfigureAwait(false))
            || !TrailSwitch.TryDay(await settings.TextAsync(HrmSettingKeys.HrmTrailLegalReviewOn, companyId, ct).ConfigureAwait(false), out _))
        {
            return new TrailCompany(TrailErrors.LegalReviewMissing, null, null);
        }

        if (await TrailRows.PolicyAsync(db, companyId, ct).ConfigureAwait(false) is not { } policy)
        {
            return new TrailCompany(TrailErrors.RulesMissing, null, null);
        }

        var notice = await db.Set<TrailNotice>().AsNoTracking().Where(n => n.CompanyId == companyId && n.Status == "published" && n.PublishedAt >= policy.NoticeAfter)
            .Select(n => (int?)n.VersionNo).MaxAsync(ct).ConfigureAwait(false);
        return new TrailCompany(notice is null ? TrailErrors.NoticeMissing : null, policy, notice);
    }

    public async Task<TrailCompany> StateAsync(Guid companyId, CancellationToken ct) =>
        await settings.BoolAsync(HrmSettingKeys.HrmTrailEnabled, companyId, ct).ConfigureAwait(false) ? await ReadyAsync(companyId, ct).ConfigureAwait(false) : new TrailCompany(TrailErrors.Off, null, null);
}

/// <summary>
/// Whom a trail assignment covers and when (slice S1.81b; R-1930 to R-1933): the versions in force, matched on the person's own details of the day. Reads under no permission of the caller; the
/// services decide what may be shown. A rule or a unit one person made alone covers newcomers only while everybody its maker has assigned is no more than one person may assign (X1, R-3335).
/// </summary>
internal sealed class TrailCoverage(HrmDbContext db, IOrgStructure org)
{
    private static readonly IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> NoSubtrees = new Dictionary<Guid, IReadOnlySet<Guid>>();

    /// <summary>The versions covering a person by their details of a day, each with the time it is in force.</summary>
    public async Task<IReadOnlyList<(TrailVersion Version, TrailSpan Span)>> OfAsync(Employment person, DateOnly day, TimeZoneInfo zone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var versions = await VersionsAsync(person.CompanyId, day, day.AddDays(1), ct).ConfigureAwait(false);
        if (versions.Count == 0 || await PolicyAttributeReader.OneAsync(db, person.Id, day, ct).ConfigureAwait(false) is not { } who)
        {
            return [];
        }

        var policy = await TrailRows.PolicyAsync(db, person.CompanyId, ct).ConfigureAwait(false);
        var isProtected = policy is not null && await db.Set<TrailProtectedMember>().AsNoTracking().AnyAsync(m => m.PolicyId == policy.Id && m.EmploymentId == person.Id, ct).ConfigureAwait(false);
        var subtrees = await SubtreesAsync(versions, day, ct).ConfigureAwait(false);
        var covering = versions.FindAll(v => TrailRules.Covers(v, who, person.UserRef, isProtected, subtrees));
        foreach (var version in covering.Where(v => TrailRules.MadeAlone(v) && !v.Members.Contains(person.Id)).ToList())
        {
            if (await BeyondAsync(person.CompanyId, version.Maker, day, ct).ConfigureAwait(false))
            {
                covering.Remove(version);
            }
        }

        return [.. covering.Select(v => (v, TrailRules.InForce(v, zone)))];
    }

    /// <summary>
    /// The employments of a company an assignment covers on a day (an ended version covers until its instant, so it counts for that day); with <paramref name="at"/>, by their details of the day,
    /// only those a version covers at that instant.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> PeopleAsync(Guid companyId, DateOnly day, CancellationToken ct, (DateTimeOffset Instant, TimeZoneInfo Zone)? at = null)
    {
        var versions = await VersionsAsync(companyId, day, at is null ? day : day.AddDays(1), ct).ConfigureAwait(false);
        versions.RemoveAll(v => at is { } a && !TrailRules.InForce(v, a.Zone).Holds(a.Instant));
        if (versions.Count == 0)
        {
            return [];
        }

        var guarded = await TrailRows.ProtectedAsync(db, (await TrailRows.PolicyAsync(db, companyId, ct).ConfigureAwait(false))?.Id, ct).ConfigureAwait(false);
        var beyond = new HashSet<Guid>();
        foreach (var maker in versions.Where(TrailRules.MadeAlone).Select(v => v.Maker).Distinct())
        {
            if (await BeyondAsync(companyId, maker, day, ct).ConfigureAwait(false))
            {
                beyond.Add(maker);
            }
        }

        bool Waits(TrailVersion v, Guid employment) => TrailRules.MadeAlone(v) && beyond.Contains(v.Maker) && !v.Members.Contains(employment);
        return [.. (await MatchAsync(companyId, versions, TrailRows.Shown, day, (v, who, user, trees) => TrailRules.Covers(v, who, user, guarded.Contains(who.EmploymentId), trees) && !Waits(v, who.EmploymentId), ct)
            .ConfigureAwait(false)).Select(p => p.Id)];
    }

    /// <summary>Everybody a version would name on a day, its maker included, with their users.</summary>
    public Task<List<(Guid Id, Guid? User)>> NamedAsync(Guid companyId, TrailVersion version, DateOnly day, CancellationToken ct) =>
        MatchAsync(companyId, [version], TrailRows.Current, day, (v, who, _, trees) => TrailRules.Names(v, who, trees), ct);

    /// <summary>
    /// Everybody the assignments one person made name, started or planned, approved ones too, each once (X1, R-3334): as they stand on <paramref name="day"/>, a planned one on its first day.
    /// <paramref name="except"/> is the assignment being changed, which counts as it will be.
    /// </summary>
    public async Task<HashSet<Guid>> AssignedByAsync(Guid companyId, Guid maker, DateOnly day, Guid? except, CancellationToken ct)
    {
        var rows = await db.Set<TrailAssignment>().AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.CreatedBy == maker && a.WithdrawnAt == null && a.EndedAt == null && a.ValidTo > day && (except == null || a.SeriesId != except)).ToListAsync(ct).ConfigureAwait(false);
        var people = new HashSet<Guid>();
        foreach (var version in await ReadAsync(rows, ct).ConfigureAwait(false))
        {
            people.UnionWith((await NamedAsync(companyId, version, version.From > day ? version.From : day, ct).ConfigureAwait(false)).Select(p => p.Id));
        }

        return people;
    }

    /// <summary>Whether one person has assigned more people than one person may (X1, R-3334, R-3335).</summary>
    private async Task<bool> BeyondAsync(Guid companyId, Guid maker, DateOnly day, CancellationToken ct) =>
        TrailRules.NeedsSecondPerson((await AssignedByAsync(companyId, maker, day, null, ct).ConfigureAwait(false)).Count,
            (await TrailRows.PolicyAsync(db, companyId, ct).ConfigureAwait(false))?.ApprovalAbove, anyProtected: false);

    /// <summary>The ones among the people a version names who wait for a second person's approval because the assignment has grown (X1, R-3335).</summary>
    public async Task<HashSet<Guid>> WaitingAsync(Guid companyId, TrailVersion version, IReadOnlyCollection<(Guid Id, Guid? User)> people, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        var newcomers = TrailRules.MadeAlone(version) ? people.Select(p => p.Id).Where(p => !version.Members.Contains(p)).ToHashSet() : [];
        return newcomers.Count > 0 && await BeyondAsync(companyId, version.Maker, day, ct).ConfigureAwait(false) ? newcomers : [];
    }

    private async Task<List<(Guid Id, Guid? User)>> MatchAsync(Guid companyId, List<TrailVersion> versions, string[] statuses, DateOnly day,
        Func<TrailVersion, PolicyAttributes, Guid?, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>, bool> matches, CancellationToken ct)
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

    private async Task<List<TrailVersion>> VersionsAsync(Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await db.Set<TrailAssignment>().AsNoTracking().Where(a => a.CompanyId == companyId && a.WithdrawnAt == null && a.ValidFrom <= to && a.ValidTo > from).ToListAsync(ct).ConfigureAwait(false);
        return await ReadAsync(rows, ct).ConfigureAwait(false);
    }

    /// <summary>Stored versions as the rules read them, with the people they name or that were counted when they were made.</summary>
    public async Task<List<TrailVersion>> ReadAsync(IReadOnlyCollection<TrailAssignment> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = rows.Select(r => r.Id).ToList();
        var members = ids.Count == 0 ? [] : await db.Set<TrailAssignmentMember>().AsNoTracking().Where(m => ids.Contains(m.AssignmentId)).Select(m => new { m.AssignmentId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        var byVersion = members.ToLookup(m => m.AssignmentId, m => m.EmploymentId);
        // A stored rule that no longer reads covers nobody.
        return [.. rows.Select(r => VersionOf(r, byVersion[r.Id])).Where(v => v.Rule is not null || v.Members.Count > 0)];
    }

    public static TrailVersion VersionOf(TrailAssignment row, IEnumerable<Guid> members)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new TrailVersion(row.Id, RuleOf(row.TargetKind, row.Rule, row.OrgUnitId, row.IncludeSubUnits), members.ToHashSet(), row.ValidFrom, row.ValidTo!.Value, row.EndedAt, row.CreatedBy, row.ApprovedBy);
    }

    public static PolicyRule? RuleOf(string kind, JsonDocument? rule, Guid? unit, bool subUnits) => kind switch
    {
        TrailTargets.Rule when rule is not null => PolicyRules.Parse(rule.RootElement, PolicyRules.Attributes).Rule,
        TrailTargets.Unit when unit is { } id => TrailRules.UnitRule(id, subUnits),
        _ => null,
    };

    private async Task<IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>> SubtreesAsync(List<TrailVersion> versions, DateOnly day, CancellationToken ct)
    {
        var roots = versions.Where(v => v.Rule is not null).SelectMany(v => PolicyRules.SubtreeRoots(v.Rule!)).Distinct().ToList();
        return roots.Count == 0 ? NoSubtrees : await org.SubtreesAsync(roots, day, ct).ConfigureAwait(false);
    }
}
