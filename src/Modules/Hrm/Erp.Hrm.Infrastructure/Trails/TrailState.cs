using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Infrastructure.Employments;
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
/// services decide what may be shown. A rule or a unit one person made alone covers newcomers only while everybody its maker has assigned is no more than one person may assign (X1, R-3335); a moment
/// in the past is judged by the assignments and the number as they stood then (R-3336). One instance answers one piece of work: it reads the people of a company once per day.
/// </summary>
internal sealed class TrailCoverage(HrmDbContext db, IOrgStructure org)
{
    private static readonly IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> NoSubtrees = new Dictionary<Guid, IReadOnlySet<Guid>>();

    /// <summary>How long a transaction that writes an assignment or the rules may still run after the time it writes: a session opened so shortly before is asked again.</summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    private readonly Dictionary<(Guid Company, DateOnly Day), List<Person>> _people = [];

    private sealed record RunningSession(Guid Id, Guid Employment, DateOnly Day, Guid Assignment);

    private sealed record Person(Guid Id, Guid? User, string Status, DateOnly Joined, DateOnly? Left, DateTimeOffset Known, PolicyAttributes Details);

    /// <summary>
    /// The versions covering a person by their details of a day, each with the time it covers them. <paramref name="opened"/> is the person's running or ended session: the check-in has asked whom its
    /// assignment names and whether they wait, and whatever ends that later ends the session (<see cref="CloseAsync"/>), so its points are judged by the session and not by the details of now (R-3336).
    /// </summary>
    public async Task<IReadOnlyList<(TrailVersion Version, TrailSpan Span)>> OfAsync(Employment person, DateOnly day, TimeZoneInfo zone, CancellationToken ct, TrailSession? opened = null)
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
        var made = await OwnEmployment.OfUsersAsync(db, versions.SelectMany(v => new Guid?[] { v.Maker, v.Approver }), ct).ConfigureAwait(false);
        var found = new List<(TrailVersion, TrailSpan)>();
        foreach (var version in versions)
        {
            var signer = Signer(made, person.Id, person.UserRef, version);
            var admitted = opened?.AssignmentId == version.Id;
            if (admitted ? !TrailRules.MayCover(version, signer, isProtected) : !TrailRules.Covers(version, who, signer, isProtected, subtrees))
            {
                continue;
            }

            var span = TrailRules.InForce(version, zone);
            if (!TrailRules.MadeAlone(version) || version.Members.Contains(person.Id))
            {
                found.Add((version, span));
                continue;
            }

            found.AddRange((await RoomAsync(person.CompanyId, version.Maker, day, zone, ct, admitted ? opened!.CreatedAt - Overlap : null).ConfigureAwait(false)).Select(r => TrailRules.Common(span, r)).OfType<TrailSpan>().Select(r => (version, r)));
        }

        return found;
    }

    /// <summary>
    /// The employments of a company an assignment covers at some time of a day, and those recorded on it: they were covered then, whatever has changed since (R-3338). With <paramref name="at"/>, by
    /// their details of the day, only those a version covers at that instant.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> PeopleAsync(Guid companyId, DateOnly day, TimeZoneInfo zone, CancellationToken ct, DateTimeOffset? at = null)
    {
        var versions = await VersionsAsync(companyId, day, at is null ? day : day.AddDays(1), ct).ConfigureAwait(false);
        versions.RemoveAll(v => at is { } a && !TrailRules.InForce(v, zone).Holds(a));
        var guarded = await TrailRows.ProtectedAsync(db, (await TrailRows.PolicyAsync(db, companyId, ct).ConfigureAwait(false))?.Id, ct).ConfigureAwait(false);
        var whole = new TrailSpan(TrailRules.StartOf(day, zone), TrailRules.StartOf(day.AddDays(1), zone));
        var beyond = new HashSet<Guid>();
        foreach (var maker in versions.Where(TrailRules.MadeAlone).Select(v => v.Maker).Distinct())
        {
            var full = at is { } a
                ? await BeyondAsync(companyId, maker, TrailRules.DayOf(a, zone), (a, zone), ct).ConfigureAwait(false)
                : !(await RoomAsync(companyId, maker, day, zone, ct).ConfigureAwait(false)).Any(r => TrailRules.Common(whole, r) is not null);
            if (full)
            {
                beyond.Add(maker);
            }
        }

        var recorded = at is not null ? []
            : await db.Set<TrailSession>().AsNoTracking().Where(s => s.CompanyId == companyId && s.SessionDate == day).Select(s => s.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var named = recorded.Where(e => !guarded.Contains(e));
        if (versions.Count == 0)
        {
            return [.. named];
        }

        bool Waits(TrailVersion v, Guid employment) => TrailRules.MadeAlone(v) && beyond.Contains(v.Maker) && !v.Members.Contains(employment);
        return [.. (await MatchAsync(companyId, versions, p => TrailRows.Shown.Contains(p.Status), day, (v, who, user, trees) => TrailRules.Covers(v, who, user, guarded.Contains(who.EmploymentId), trees) && !Waits(v, who.EmploymentId), ct)
            .ConfigureAwait(false)).Select(p => p.Id).Union(named)];
    }

    /// <summary>
    /// Ends every session of a company that ran at <paramref name="at"/> and that no assignment covers then (R-1931, R-3336), also one that has ended later meanwhile, by a check-out for example:
    /// called by whatever may have ended somebody's cover, in its transaction. One reading serves everybody, whatever their number; with <paramref name="about"/> only one person was hired or moved, and
    /// nobody is read when that can touch no session (<see cref="TouchedAsync"/>). Answers how many ended.
    /// </summary>
    public async Task<int> CloseAsync(Guid companyId, TimeZoneInfo zone, DateTimeOffset at, DateTimeOffset now, Guid actor, CancellationToken ct, Guid? about = null)
    {
        var (first, last) = (TrailRules.DayOf(at, zone).AddDays(-2), TrailRules.DayOf(at, zone).AddDays(1)); // a trail lasts less than a day; the days let the index find them
        var running = await db.Set<TrailSession>().AsNoTracking()
            .Where(s => s.CompanyId == companyId && s.SessionDate >= first && s.SessionDate <= last && s.OpenedAt <= at && (s.ClosedAt == null || s.ClosedAt > at))
            .Select(s => new RunningSession(s.Id, s.EmploymentId, s.SessionDate, s.AssignmentId)).ToListAsync(ct).ConfigureAwait(false);
        if (about is { } person && running.Count > 0)
        {
            running = await TouchedAsync(companyId, running, person, ct).ConfigureAwait(false);
        }

        var ended = 0;
        foreach (var day in running.GroupBy(s => s.Day))
        {
            var covered = (await PeopleAsync(companyId, day.Key, zone, ct, at).ConfigureAwait(false)).ToHashSet();
            var over = day.Where(s => !covered.Contains(s.Employment)).Select(s => s.Id).ToList();
            ended += over.Count == 0 ? 0 : await TrailEnding.CloseAsync(db, s => over.Contains(s.Id), at, TrailEnds.AssignmentEnded, now, actor, ct).ConfigureAwait(false);
        }

        return ended;
    }

    /// <summary>
    /// The sessions the hire or the move of one person can touch: their own, and, where an assignment of the same maker names them, those of people who have joined an assignment made alone. The
    /// people it was made for, and those of an assignment a second person approved, are recorded whoever comes.
    /// </summary>
    private async Task<List<RunningSession>> TouchedAsync(Guid companyId, List<RunningSession> running, Guid about, CancellationToken ct)
    {
        var ids = running.Select(s => s.Assignment).Distinct().ToList();
        var versions = (await ReadAsync(await db.Set<TrailAssignment>().AsNoTracking().Where(a => ids.Contains(a.Id)).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        var makers = new Dictionary<(Guid Maker, DateOnly Day), bool>();
        var touched = new List<RunningSession>();
        foreach (var session in running)
        {
            if (session.Employment != about && versions.TryGetValue(session.Assignment, out var version))
            {
                if (!TrailRules.MadeAlone(version) || version.Members.Contains(session.Employment))
                {
                    continue;
                }

                if (!makers.TryGetValue((version.Maker, session.Day), out var counted))
                {
                    makers[(version.Maker, session.Day)] = counted = await CountedAsync(companyId, version.Maker, about, session.Day, ct).ConfigureAwait(false);
                }

                if (!counted)
                {
                    continue;
                }
            }

            touched.Add(session);
        }

        return touched;
    }

    /// <summary>Whether an assignment of one maker, whatever its state, names a person from a day on (as <see cref="AssignedAsync"/> asks it of everybody).</summary>
    private async Task<bool> CountedAsync(Guid companyId, Guid maker, Guid person, DateOnly day, CancellationToken ct)
    {
        var rows = await db.Set<TrailAssignment>().AsNoTracking().Where(a => a.CompanyId == companyId && a.CreatedBy == maker && a.ValidTo > day).ToListAsync(ct).ConfigureAwait(false);
        foreach (var version in await ReadAsync(rows, ct).ConfigureAwait(false))
        {
            foreach (var on in new[] { day, version.From > day ? version.From : day.AddDays(1) }) // the days the room is asked for (RoomAsync), a planned one's first day
            {
                if (await PolicyAttributeReader.OneAsync(db, person, on, ct).ConfigureAwait(false) is { } who && TrailRules.Names(version, who, await SubtreesAsync([version], on, ct).ConfigureAwait(false)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Everybody a version would name on a day, its maker included, with their users.</summary>
    public Task<List<(Guid Id, Guid? User)>> NamedAsync(Guid companyId, TrailVersion version, DateOnly day, CancellationToken ct) =>
        MatchAsync(companyId, [version], p => TrailRows.Current.Contains(p.Status), day, (v, who, _, trees) => TrailRules.Names(v, who, trees), ct);

    /// <summary>
    /// Everybody the assignments one person made name, started or planned, approved ones too, each once (X1, R-3334): as they stand on <paramref name="day"/>, a planned one on its first day.
    /// <paramref name="except"/> is the assignment being changed, which counts as it will be.
    /// </summary>
    public Task<HashSet<Guid>> AssignedByAsync(Guid companyId, Guid maker, DateOnly day, Guid? except, CancellationToken ct) => AssignedAsync(companyId, maker, day, null, except, ct);

    /// <summary>As <see cref="AssignedByAsync"/>, with <paramref name="then"/> as it stood at that instant: assignments made since do not count, those ended since do, and so does who has left since (R-3336).</summary>
    private async Task<HashSet<Guid>> AssignedAsync(Guid companyId, Guid maker, DateOnly day, (DateTimeOffset At, TimeZoneInfo Zone)? then, Guid? except, CancellationToken ct)
    {
        var query = db.Set<TrailAssignment>().AsNoTracking().Where(a => a.CompanyId == companyId && a.CreatedBy == maker && a.ValidTo > day && (except == null || a.SeriesId != except));
        var at = then?.At;
        query = at is null ? query.Where(a => a.WithdrawnAt == null && a.EndedAt == null)
            : query.Where(a => a.CreatedAt <= at && (a.WithdrawnAt == null || a.WithdrawnAt > at) && (a.EndedAt == null || a.EndedAt > at));
        var known = then is { } t ? TrailRules.StartOf(day.AddDays(1), t.Zone) : (DateTimeOffset?)null;
        var people = new HashSet<Guid>();
        foreach (var version in await ReadAsync(await query.ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false))
        {
            var first = version.From > day ? version.From : day;
            bool Counts(Person p) => known is null ? TrailRows.Current.Contains(p.Status) : p.Known < known && (TrailRows.Current.Contains(p.Status) || p.Left >= first);
            people.UnionWith((await MatchAsync(companyId, [version], Counts, first, (v, who, _, trees) => TrailRules.Names(v, who, trees), ct).ConfigureAwait(false)).Select(p => p.Id));
        }

        return people;
    }

    /// <summary>Whether one person has assigned more people than one person may (X1, R-3334, R-3335), now or as it stood at an instant.</summary>
    private async Task<bool> BeyondAsync(Guid companyId, Guid maker, DateOnly day, (DateTimeOffset At, TimeZoneInfo Zone)? then, CancellationToken ct)
    {
        var policy = then is { } t ? await TrailRows.PolicyAtAsync(db, companyId, t.At, ct).ConfigureAwait(false) : await TrailRows.PolicyAsync(db, companyId, ct).ConfigureAwait(false);
        return TrailRules.NeedsSecondPerson((await AssignedAsync(companyId, maker, day, then, null, ct).ConfigureAwait(false)).Count, policy?.ApprovalAbove, anyProtected: false);
    }

    /// <summary>
    /// When, from the start of a day on, one person has assigned no more people than one person may (R-3336): asked at the start of the day and of the next one, and at every time one of their
    /// assignments was made or ended or the company's rules changed; the last answer holds on. With <paramref name="since"/> there was room until then, and only what was written after it is asked, so
    /// the ordinary batch of a running session reads nobody else.
    /// </summary>
    private async Task<IReadOnlyList<TrailSpan>> RoomAsync(Guid companyId, Guid maker, DateOnly day, TimeZoneInfo zone, CancellationToken ct, DateTimeOffset? since = null)
    {
        var (from, next, to) = (TrailRules.StartOf(day, zone), TrailRules.StartOf(day.AddDays(1), zone), TrailRules.StartOf(day.AddDays(2), zone));
        var made = await db.Set<TrailAssignment>().AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.CreatedBy == maker && ((a.CreatedAt > from && a.CreatedAt < to) || (a.WithdrawnAt > from && a.WithdrawnAt < to) || (a.EndedAt > from && a.EndedAt < to)))
            .Select(a => new { a.CreatedAt, a.WithdrawnAt, a.EndedAt }).ToListAsync(ct).ConfigureAwait(false);
        var rules = await db.Set<TrailPolicy>().AsNoTracking().Where(p => p.CompanyId == companyId && p.CreatedAt > from && p.CreatedAt < to).Select(p => p.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        var times = made.SelectMany(a => new[] { a.CreatedAt, a.WithdrawnAt, a.EndedAt }).OfType<DateTimeOffset>().Concat(rules).Where(t => t > (since ?? from) && t > from && t < to).Concat(since is null ? [from, next] : []).Distinct().Order();
        List<(DateTimeOffset, bool)> values = since is null ? [] : [(from, true)];
        foreach (var t in times)
        {
            var room = !await BeyondAsync(companyId, maker, t < next ? day : day.AddDays(1), (t, zone), ct).ConfigureAwait(false);
            if (values.Count == 0 || values[^1].Item2 != room)
            {
                values.Add((t, room)); // a time that changes nothing splits no stretch
            }
        }

        return TrailRules.OnSpans(values);
    }

    /// <summary>The ones among the people a version names who wait for a second person's approval because the assignment has grown (X1, R-3335).</summary>
    public async Task<HashSet<Guid>> WaitingAsync(Guid companyId, TrailVersion version, IReadOnlyCollection<(Guid Id, Guid? User)> people, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        var newcomers = TrailRules.MadeAlone(version) ? people.Select(p => p.Id).Where(p => !version.Members.Contains(p)).ToHashSet() : [];
        return newcomers.Count > 0 && await BeyondAsync(companyId, version.Maker, day, null, ct).ConfigureAwait(false) ? newcomers : [];
    }

    private async Task<List<(Guid Id, Guid? User)>> MatchAsync(Guid companyId, List<TrailVersion> versions, Func<Person, bool> counted, DateOnly day,
        Func<TrailVersion, PolicyAttributes, Guid?, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>, bool> matches, CancellationToken ct)
    {
        var people = versions.TrueForAll(v => v.Rule is null)
            ? await ReadPeopleAsync(companyId, [.. versions.SelectMany(v => v.Members).Distinct()], [], ct).ConfigureAwait(false)
            : await CompanyAsync(companyId, day, ct).ConfigureAwait(false);
        var subtrees = await SubtreesAsync(versions, day, ct).ConfigureAwait(false);
        var made = await OwnEmployment.OfUsersAsync(db, versions.SelectMany(v => new Guid?[] { v.Maker, v.Approver }), ct).ConfigureAwait(false);
        return [.. people.Where(p => p.Joined <= day && counted(p) && versions.Exists(v => matches(v, p.Details, Signer(made, p.Id, p.User, v), subtrees)))
            .Select(p => (p.Id, versions.Select(v => Signer(made, p.Id, null, v)).FirstOrDefault(u => u is not null) ?? p.User))];
    }

    /// <summary>The sign-in by which the person of an employment made or approved the version, whatever employment of theirs carries it; else the employment's own (X4, R-3892).</summary>
    private static Guid? Signer(ILookup<Guid, Guid> made, Guid employmentId, Guid? user, TrailVersion version) =>
        made[employmentId].Where(u => u == version.Maker || u == version.Approver).Select(u => (Guid?)u).FirstOrDefault() ?? user;

    /// <summary>Everybody of a company with their details of a day, read once.</summary>
    private async Task<List<Person>> CompanyAsync(Guid companyId, DateOnly day, CancellationToken ct)
    {
        if (!_people.TryGetValue((companyId, day), out var people))
        {
            people = await ReadPeopleAsync(companyId, null, await PolicyAttributeReader.CompanyAttributesAsync(db, companyId, TrailRows.Shown, day, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            _people[(companyId, day)] = people;
        }

        return people;
    }

    private async Task<List<Person>> ReadPeopleAsync(Guid companyId, List<Guid>? named, Dictionary<Guid, PolicyAttributes> details, CancellationToken ct) =>
        [.. (await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && TrailRows.Shown.Contains(e.Status) && (named == null || named.Contains(e.Id)))
            .Select(e => new { e.Id, e.UserRef, e.Status, e.JoiningDate, e.SeparationDate, e.CreatedAt }).ToListAsync(ct).ConfigureAwait(false))
            .Select(e => new Person(e.Id, e.UserRef, e.Status, e.JoiningDate, e.SeparationDate, e.CreatedAt, details.GetValueOrDefault(e.Id) ?? NoDetails(e.Id, companyId)))];

    private static PolicyAttributes NoDetails(Guid employment, Guid company) => new(employment, company, string.Empty, string.Empty, false, null, null, null, null, default, null);

    private async Task<List<TrailVersion>> VersionsAsync(Guid companyId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await db.Set<TrailAssignment>().AsNoTracking().Where(a => a.CompanyId == companyId && a.WithdrawnAt == null && a.ValidFrom <= to && a.ValidTo > from).ToListAsync(ct).ConfigureAwait(false);
        return await ReadAsync(rows, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stored versions as the rules read them, with the people they name or that were counted when they were made. A rule or a unit made alone before these were kept (R-3335) has none stored: its
    /// first people are those it names on its first day, until the daily job has written them down (<see cref="KeepFirstAsync"/>, R-3337).
    /// </summary>
    public async Task<List<TrailVersion>> ReadAsync(IReadOnlyCollection<TrailAssignment> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = rows.Select(r => r.Id).ToList();
        var members = ids.Count == 0 ? [] : await db.Set<TrailAssignmentMember>().AsNoTracking().Where(m => ids.Contains(m.AssignmentId)).Select(m => new { m.AssignmentId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        var byVersion = members.ToLookup(m => m.AssignmentId, m => m.EmploymentId);
        var versions = new List<TrailVersion>();
        foreach (var version in rows.Select(r => VersionOf(r, byVersion[r.Id])).Where(v => v.Rule is not null || v.Members.Count > 0)) // a stored rule that no longer reads covers nobody
        {
            versions.Add(TrailRules.MadeAlone(version) && version.Members.Count == 0
                ? version with { Members = await FirstAsync(rows.First(r => r.Id == version.Id), version, ct).ConfigureAwait(false) } : version);
        }

        return versions;
    }

    private async Task<HashSet<Guid>> FirstAsync(TrailAssignment row, TrailVersion version, CancellationToken ct) =>
        [.. (await MatchAsync(row.CompanyId, [version], p => p.Known <= row.CreatedAt, version.From, (v, who, _, trees) => TrailRules.Names(v, who, trees), ct).ConfigureAwait(false)).Select(p => p.Id)];

    /// <summary>Writes down the first people of the versions that have none stored (R-3337).</summary>
    public async Task KeepFirstAsync(IReadOnlyCollection<TrailAssignment> rows, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = rows.Select(r => r.Id).ToList();
        var kept = (await db.Set<TrailAssignmentMember>().Where(m => ids.Contains(m.AssignmentId)).Select(m => m.AssignmentId).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        foreach (var version in await ReadAsync([.. rows.Where(r => !kept.Contains(r.Id))], ct).ConfigureAwait(false))
        {
            var company = rows.First(r => r.Id == version.Id).CompanyId;
            db.AddRange(version.Members.Select(e => new TrailAssignmentMember { Id = Guid.CreateVersion7(now), CompanyId = company, AssignmentId = version.Id, EmploymentId = e, CreatedAt = now, CreatedBy = actor }));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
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
