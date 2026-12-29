using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;

namespace Erp.Hrm.Application.Trails;

/// <summary>What a version of a trail assignment names (R-1930).</summary>
public static class TrailTargets
{
    public const string Employees = "employees";
    public const string Rule = "rule";
    public const string Unit = "unit";
}

/// <summary>A person's answer to a trail notice (R-1936).</summary>
public static class TrailDecisions
{
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Withdrawn = "withdrawn";

    public static IReadOnlyList<string> All { get; } = [Accepted, Declined, Withdrawn];
}

/// <summary>Why a session ended or must end (R-1937).</summary>
public static class TrailEnds
{
    public const string CheckOut = "check_out";
    public const string ShiftEnd = "shift_end";
    public const string DailyLimit = "daily_limit";
    public const string AssignmentEnded = "assignment_ended";
    public const string ConsentWithdrawn = "consent_withdrawn";
    public const string SignOut = "sign_out";
    public const string DeviceEnded = "device_ended";
    public const string PermissionRemoved = "permission_removed";
    public const string Leave = "leave";
}

/// <summary>Why nothing was recorded for a while, as the phone reports it (R-1939).</summary>
public static class TrailGapKinds
{
    public const string Pause = "pause";
    public const string PermissionOff = "permission_off";
    public const string AppStopped = "app_stopped";

    public static IReadOnlyList<string> All { get; } = [Pause, "no_signal", PermissionOff, "location_off", "battery", "device_off", AppStopped];
}

/// <summary>A stretch of time, its end not included.</summary>
public readonly record struct TrailSpan(DateTimeOffset From, DateTimeOffset To)
{
    public bool Holds(DateTimeOffset at) => at >= From && at < To;
}

/// <summary>
/// The recording rules of a company (a version of <c>hrm.trail_policies</c>) as the pure rules read them. No number here has a default but the display delay (R-1934).
/// </summary>
public sealed record TrailRecording(
    int SampleIntervalMinutes, int MinMovementM, int AccuracyCeilingM, int MaxPointsPerDay, int MaxMinutesPerDay, int GraceMinutes, int RetentionDays, int DisplayDelayMinutes,
    int? BatteryFloorPercent, bool PauseAllowed, int? PausesPerDay, int? PauseMaxMinutes, int? ApprovalAbove);

/// <summary>
/// A version of an assignment as the rules read it: whom it names, its first day, the day after its last one, the instant it was ended before that, and the two people who made it so.
/// <paramref name="Rule"/> is the rule of a rule or unit version; null for named employees. <paramref name="Members"/> are the named employees, or who a rule or unit version named when one person alone
/// made it (X1, R-3335).
/// </summary>
public sealed record TrailVersion(Guid Id, PolicyRule? Rule, IReadOnlySet<Guid> Members, DateOnly From, DateOnly To, DateTimeOffset? EndedAt, Guid Maker, Guid? Approver);

/// <summary>What a new version does to an earlier one of its series.</summary>
public enum TrailEffect
{
    None,
    End,
    Withdraw,
}

/// <summary>Whether a check-in opens a session, and its latest end (R-1937).</summary>
public sealed record TrailOpening(bool Opens, DateTimeOffset MustCloseAt, string MustCloseReason);

/// <summary>
/// The pure rules of trail assignments, the company's rules, consent and sessions (slice S1.81b, CR-199 Part B; R-1930 to R-1937). Points are judged by <see cref="TrailPointRules"/>.
/// </summary>
public static class TrailRules
{
    public const int MaxMembers = 500;
    public const int MaxReason = 2000;
    public const int MaxTeamDays = 7;

    /// <summary>R-1911: keeping positions longer than this needs a second person.</summary>
    public const int RetentionAlone = 365;

    /// <summary>The display delay when the company sets none, and the shortest it may set (R-1934).</summary>
    public const int MinDisplayDelay = 15;

    /// <summary>The version of the acceptable-use text of trails (R-1942). A new text is a release change and asks again.</summary>
    public const int UseTextVersion = 1;

    // ------------------------------------------------------------------ assignments

    /// <summary>The next working day after <paramref name="today"/> by the company's weekly off days and holidays; the next day when a year holds none.</summary>
    public static DateOnly NextWorkingDay(DateOnly today, IReadOnlySet<DayOfWeek> off, IReadOnlySet<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(off);
        ArgumentNullException.ThrowIfNull(holidays);
        for (var i = 1; i <= 366; i++)
        {
            var day = today.AddDays(i);
            if (!off.Contains(day.DayOfWeek) && !holidays.Contains(day))
            {
                return day;
            }
        }

        return today.AddDays(1);
    }

    /// <summary>The dates of a first version or a change (R-1931): both given, from the earliest day on, the end after the first day.</summary>
    public static IReadOnlyDictionary<string, string[]> Dates(DateOnly? from, DateOnly? to, DateOnly earliest)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (from is not { } start || start < earliest)
        {
            errors["validFrom"] = [TrailErrors.TooEarly];
        }

        if (to is not { } end)
        {
            errors["validTo"] = [TrailErrors.LastDayRequired];
        }
        else if (from is { } first && end <= first)
        {
            errors["validTo"] = [TrailErrors.ToBeforeFrom];
        }

        return errors;
    }

    /// <summary>The first day after an approval: the day asked for, or the earliest day when that has passed (R-1931).</summary>
    public static DateOnly StartAfterApproval(DateOnly asked, DateOnly earliest) => asked > earliest ? asked : earliest;

    /// <summary>A second person approves more people than the company's number, any number while there is none, and anybody protected (R-1933).</summary>
    public static bool NeedsSecondPerson(int people, int? above, bool anyProtected) => anyProtected || above is not { } n || people > n;

    /// <summary>What happens to an earlier version when its series changes on <paramref name="day"/>.</summary>
    public static TrailEffect EffectOn(DateOnly from, DateOnly to, bool over, DateOnly day) =>
        over || to <= day ? TrailEffect.None : from >= day ? TrailEffect.Withdraw : TrailEffect.End;

    /// <summary>Whether the version's words name the person, its maker included (the check that refuses an assignment of oneself).</summary>
    public static bool Names(TrailVersion version, PolicyAttributes who, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> subtrees)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(who);
        return version.Rule is null ? version.Members.Contains(who.EmploymentId) : who.HasAssignment && PolicyRules.Evaluate(version.Rule, who, subtrees).Met;
    }

    /// <summary>
    /// Whether the version goes on taking in people without a second person having read that it does: a rule or a unit one person made alone (X1, R-3335). <see cref="TrailVersion.Members"/> are then the
    /// people counted when it was made; the others wait while its maker has assigned more people than one person may.
    /// </summary>
    public static bool MadeAlone(TrailVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Rule is not null && version.Approver is null;
    }

    /// <summary>
    /// Whether the version covers a person: it names them, they neither made nor approved it (R-1932), and, when they are protected, a second person approved it (R-1933), so nobody
    /// protected slips in through a unit or a rule one person made alone.
    /// </summary>
    public static bool Covers(TrailVersion version, PolicyAttributes who, Guid? user, bool isProtected, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> subtrees) =>
        MayCover(version, user, isProtected) && Names(version, who, subtrees);

    /// <summary>The part of <see cref="Covers"/> that does not ask whom the version names: the person neither made nor approved it, and a protected one was approved by a second person.</summary>
    public static bool MayCover(TrailVersion version, Guid? user, bool isProtected)
    {
        ArgumentNullException.ThrowIfNull(version);
        var own = user is { } u && (u == version.Maker || u == version.Approver);
        return !own && (!isProtected || version.Approver is not null);
    }

    /// <summary>What two stretches have in common; null when they do not meet.</summary>
    public static TrailSpan? Common(TrailSpan a, TrailSpan b)
    {
        var (from, to) = (a.From > b.From ? a.From : b.From, a.To < b.To ? a.To : b.To);
        return from < to ? new TrailSpan(from, to) : null;
    }

    /// <summary>The day of an instant in a time zone.</summary>
    public static DateOnly DayOf(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>When a version is in force: its days in the company's time zone, cut at the instant it was ended.</summary>
    public static TrailSpan InForce(TrailVersion version, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(version);
        var (from, to) = (StartOf(version.From, zone), StartOf(version.To, zone));
        return new TrailSpan(from, version.EndedAt is { } ended && ended < to ? ended : to);
    }

    /// <summary>The first instant of a day in a time zone; a day that starts inside a clock change starts at its first instant that exists.</summary>
    public static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone) => At(day, TimeOnly.MinValue, zone);

    /// <summary>A local time of a day as an instant.</summary>
    public static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>A unit as a rule of the policy framework, so one evaluation serves rules and units.</summary>
    public static PolicyRule UnitRule(Guid unitId, bool subUnits) =>
        new([new PolicyCondition(PolicyRules.Unit, null, PolicyRules.EqualsOp, [JsonSerializer.SerializeToElement(unitId)], subUnits)]);

    // ------------------------------------------------------------------ the company's rules

    /// <summary>The refusals of a version of the rules: every number is the company's own and must be given.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(TrailPolicyWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Number(string field, int? value, int min, int max)
        {
            if (value is not { } v)
            {
                errors[field] = [TrailErrors.NumberRequired];
            }
            else if (v < min || v > max)
            {
                errors[field] = [TrailErrors.NumberRange];
            }
        }

        Number("sampleIntervalMinutes", write.SampleIntervalMinutes, 1, 240);
        Number("minMovementM", write.MinMovementM, 0, 10_000);
        Number("accuracyCeilingM", write.AccuracyCeilingM, 1, 10_000);
        Number("maxPointsPerDay", write.MaxPointsPerDay, 1, 1440);
        Number("maxMinutesPerDay", write.MaxMinutesPerDay, 1, 1440);
        Number("graceMinutes", write.GraceMinutes, 0, 480);
        Number("retentionDays", write.RetentionDays, 1, 36_500);
        Number("displayDelayMinutes", write.DisplayDelayMinutes ?? MinDisplayDelay, MinDisplayDelay, 10_080);
        Number("batteryFloorPercent", write.BatteryFloorPercent ?? 1, 1, 99);
        Number("approvalAbove", write.ApprovalAbove ?? 1, 1, 100_000);
        if (write.PauseAllowed == true)
        {
            Number("pausesPerDay", write.PausesPerDay, 1, 50);
            Number("pauseMaxMinutes", write.PauseMaxMinutes, 1, 1440);
        }
        else if (write.PausesPerDay is not null || write.PauseMaxMinutes is not null)
        {
            errors["pauseAllowed"] = [TrailErrors.PauseOff];
        }

        return errors;
    }

    /// <summary>The checked rules of a write.</summary>
    public static TrailRecording Recording(TrailPolicyWrite w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return new TrailRecording(w.SampleIntervalMinutes!.Value, w.MinMovementM!.Value, w.AccuracyCeilingM!.Value, w.MaxPointsPerDay!.Value, w.MaxMinutesPerDay!.Value, w.GraceMinutes!.Value,
            w.RetentionDays!.Value, w.DisplayDelayMinutes ?? MinDisplayDelay, w.BatteryFloorPercent, w.PauseAllowed == true, w.PausesPerDay, w.PauseMaxMinutes, w.ApprovalAbove);
    }

    /// <summary>
    /// Whether the new rules record more, keep longer, show earlier or let a person pause less than the ones before: consent given to a notice of before no longer counts (R-1936). The first
    /// version of a company always asks for a notice after it.
    /// </summary>
    public static bool AsksAgain(TrailRecording? before, TrailRecording after)
    {
        ArgumentNullException.ThrowIfNull(after);
        return before is null
            || after.SampleIntervalMinutes < before.SampleIntervalMinutes || after.MinMovementM < before.MinMovementM || after.AccuracyCeilingM > before.AccuracyCeilingM
            || after.MaxPointsPerDay > before.MaxPointsPerDay || after.MaxMinutesPerDay > before.MaxMinutesPerDay || after.GraceMinutes > before.GraceMinutes
            || after.RetentionDays > before.RetentionDays || after.DisplayDelayMinutes < before.DisplayDelayMinutes
            || (after.BatteryFloorPercent ?? 0) < (before.BatteryFloorPercent ?? 0)
            || (after.PausesPerDay ?? 0) < (before.PausesPerDay ?? 0) || (after.PauseMaxMinutes ?? 0) < (before.PauseMaxMinutes ?? 0);
    }

    /// <summary>Whether a second person approves the rules (R-1911, R-1934): positions kept longer than a year, more people assignable by one person alone, somebody no longer protected.</summary>
    public static bool RulesNeedSecondPerson(TrailRecording? before, TrailRecording after, bool unprotects)
    {
        ArgumentNullException.ThrowIfNull(after);
        return unprotects || (after.RetentionDays > RetentionAlone && after.RetentionDays != before?.RetentionDays) || (after.ApprovalAbove ?? 0) > (before?.ApprovalAbove ?? 0);
    }

    // ------------------------------------------------------------------ consent

    /// <summary>
    /// When a person's consent holds (R-1936): from each acceptance until their next answer, until a newer notice is published, or until the first rules that ask again after the notice they
    /// accepted (<paramref name="askedAgain"/>: every such time, so a stretch between wider rules and the next notice is never covered, R-2150). <paramref name="decisions"/> are in the order
    /// they were given.
    /// </summary>
    public static IReadOnlyList<TrailSpan> Consent(IReadOnlyCollection<(int Version, DateTimeOffset PublishedAt)> notices, IReadOnlyList<(int Version, string Decision, DateTimeOffset At)> decisions,
        IReadOnlyCollection<DateTimeOffset> askedAgain)
    {
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(askedAgain);
        var spans = new List<TrailSpan>();
        for (var i = 0; i < decisions.Count; i++)
        {
            var (version, decision, at) = decisions[i];
            var published = notices.Where(n => n.Version == version).Select(n => (DateTimeOffset?)n.PublishedAt).FirstOrDefault();
            if (decision != TrailDecisions.Accepted || published is not { } shown)
            {
                continue;
            }

            var end = i + 1 < decisions.Count ? decisions[i + 1].At : DateTimeOffset.MaxValue;
            foreach (var newer in notices.Where(n => n.Version > version && n.PublishedAt < end))
            {
                end = newer.PublishedAt;
            }

            foreach (var wider in askedAgain.Where(t => t > shown && t < end))
            {
                end = wider;
            }

            if (end > at)
            {
                spans.Add(new TrailSpan(at, end));
            }
        }

        return spans;
    }

    /// <summary>
    /// The stretches a yes/no setting was on (R-2150): its value at each of <paramref name="values"/>' times, in order, holds until the next one, the last without an end.
    /// </summary>
    public static IReadOnlyList<TrailSpan> OnSpans(IReadOnlyList<(DateTimeOffset From, bool On)> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return [.. values.Select((v, i) => (v.On, Span: new TrailSpan(v.From, i + 1 < values.Count ? values[i + 1].From : DateTimeOffset.MaxValue))).Where(v => v.On).Select(v => v.Span)];
    }

    // ------------------------------------------------------------------ sessions

    /// <summary>
    /// Whether a check-in opens a session, and its latest end (R-1937): not on a weekly off day, a holiday or a day with leave; then the first of the shift's end plus the grace, what is left
    /// of the day's most minutes, and the end of the assignment. A check-in after all of them opens nothing. Without a known shift the day's most minutes alone bound it.
    /// </summary>
    public static TrailOpening Opening(DateTimeOffset checkIn, string dayType, bool leave, DateTimeOffset? shiftEnd, TrailRecording rules, TimeSpan recordedToday, DateTimeOffset assignmentEnds)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var (end, reason) = (checkIn + TimeSpan.FromMinutes(rules.MaxMinutesPerDay) - recordedToday, TrailEnds.DailyLimit);
        if (shiftEnd is { } s && s.AddMinutes(rules.GraceMinutes) < end)
        {
            (end, reason) = (s.AddMinutes(rules.GraceMinutes), TrailEnds.ShiftEnd);
        }

        if (assignmentEnds < end)
        {
            (end, reason) = (assignmentEnds, TrailEnds.AssignmentEnded);
        }

        return new TrailOpening(dayType is not ("weekly_off" or "holiday") && !leave && end > checkIn, end, reason);
    }

    /// <summary>
    /// The breaks inside a session from its break punches in time order (R-1939): each ends at the next break-in; one never ended runs to the end of the session.
    /// </summary>
    public static IReadOnlyList<TrailSpan> Breaks(IEnumerable<(DateTimeOffset At, bool Starts)> punches, DateTimeOffset sessionEnd)
    {
        ArgumentNullException.ThrowIfNull(punches);
        var breaks = new List<TrailSpan>();
        DateTimeOffset? open = null;
        foreach (var (at, starts) in punches.OrderBy(p => p.At))
        {
            if (starts)
            {
                open ??= at;
            }
            else if (open is { } from)
            {
                breaks.Add(new TrailSpan(from, at));
                open = null;
            }
        }

        if (open is { } last && last < sessionEnd)
        {
            breaks.Add(new TrailSpan(last, sessionEnd));
        }

        return breaks;
    }

    /// <summary>When a session is over for a reader: at its end, or at its latest end once that has passed; null while it runs.</summary>
    public static DateTimeOffset? Over(DateTimeOffset? closedAt, DateTimeOffset mustCloseAt, DateTimeOffset now) => closedAt ?? (now >= mustCloseAt ? mustCloseAt : null);

    /// <summary>
    /// Whether a position is still inside its time (R-1940, R-2153): its own last day has not passed, nor the shorter time the company keeps positions today. The purge clears what is not, and
    /// until it has, nobody but the person is shown it.
    /// </summary>
    public static bool Kept(DateOnly day, DateOnly until, int retentionDays, DateOnly today) => until >= today && day >= today.AddDays(-retentionDays);

    /// <summary>Whether somebody else may look at a session: only when it is over and the display delay has passed since (R-1941, no live view).</summary>
    public static bool Shown(DateTimeOffset? closedAt, DateTimeOffset mustCloseAt, int delayMinutes, DateTimeOffset now) =>
        Over(closedAt, mustCloseAt, now) is { } end && now >= end.AddMinutes(delayMinutes);
}
