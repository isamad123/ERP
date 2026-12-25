namespace Erp.Hrm.Application.Trails;

/// <summary>Whose trails a supervisory role sees (R-1949).</summary>
public static class TrailReach
{
    /// <summary>The people who report to the viewer.</summary>
    public const string Direct = "direct";

    /// <summary>Everybody below the viewer in the reporting line, the direct reports included.</summary>
    public const string Below = "below";
}

/// <summary>What of a trail is shown: when it was recorded, the route, and the time at each place.</summary>
public readonly record struct TrailSight(bool Periods, bool Route, bool Times)
{
    public bool Any => Periods || Route || Times;

    public TrailSight With(TrailSight other) => new(Periods || other.Periods, Route || other.Route, Times || other.Times);

    public TrailSight Within(TrailSight other) => new(Periods && other.Periods, Route && other.Route, Times && other.Times);

    /// <summary>The names the access log keeps of what was shown.</summary>
    public IReadOnlyList<string> Names => [.. new[] { (Periods, "periods"), (Route, "route"), (Times, "times") }.Where(p => p.Item1).Select(p => p.Item2)];
}

/// <summary>One line of the company's trail rules: a role, whose trails it sees and what of them (R-1949).</summary>
public sealed record TrailViewer(string Role, string Reach, bool Periods, bool Route, bool Times)
{
    public TrailSight Sight => new(Periods, Route, Times);
}

/// <summary>
/// Which supervisory role sees what of a trail (slice S1.81b, product owner's ruling R-1949): one line per role in the versioned trail rules. The permission <c>hrm.trails.read_team</c> says who
/// may look at all; these lines say what the role then sees. The limits of CR-199 are not part of them: no running trail, the display delay, seven days, every look logged, never why a gap.
/// </summary>
public static class TrailViewerRules
{
    public const int MaxViewers = 20;

    /// <summary>The shipped role of a direct manager.</summary>
    public const string LineManager = "line_manager";

    /// <summary>What a company starts with: the direct manager sees when recording ran, the route and the time at each place; every other role nothing.</summary>
    public static IReadOnlyList<TrailViewer> Start { get; } = [new(LineManager, TrailReach.Direct, true, true, true)];

    /// <summary>Roles that never see a trail, nor does a copy of one (CR-199 section 4): executives, payroll, finance and auditors. Support has no role at all.</summary>
    private static readonly string[] Never = ["executive", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "auditor"];

    public static bool IsBarred(string role, string? copiedFrom) => Never.Contains(role, StringComparer.Ordinal) || (copiedFrom is not null && Never.Contains(copiedFrom, StringComparer.Ordinal));

    /// <summary>The refusals of the lines as written: each role once, a reach, something shown; the time at each place only together with the route, because the one contains the other.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(IReadOnlyList<TrailViewerWrite?> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (lines.Count > MaxViewers)
        {
            errors["viewers"] = [TrailErrors.TooManyViewers];
            return errors;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var role = line?.Role?.Trim();
            var error = string.IsNullOrEmpty(role) ? TrailErrors.ViewerRoleUnknown
                : !seen.Add(role) ? TrailErrors.ViewerRoleTwice
                : line!.Reach is not (TrailReach.Direct or TrailReach.Below) ? TrailErrors.ViewerReach
                : line.Times == true && line.Route != true ? TrailErrors.ViewerTimesNeedRoute
                : line is { Periods: not true, Route: not true } ? TrailErrors.ViewerNothing
                : null;
            if (error is not null)
            {
                errors[$"viewers[{i}]"] = [error];
            }
        }

        return errors;
    }

    /// <summary>The checked lines of a write.</summary>
    public static IReadOnlyList<TrailViewer> Of(IEnumerable<TrailViewerWrite?> lines) =>
        [.. lines.Select(l => new TrailViewer(l!.Role!.Trim(), l.Reach!, l.Periods == true, l.Route == true, l.Times == true)).OrderBy(l => l.Role, StringComparer.Ordinal)];

    /// <summary>
    /// Whether some role sees more, or more people, than before. Then a second person approves the rules, and everybody is asked again with a new notice, because the notice tells them who sees
    /// their trail. Showing less applies at once.
    /// </summary>
    public static bool ShowsMore(IReadOnlyList<TrailViewer> before, IReadOnlyList<TrailViewer> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return after.Any(a => before.FirstOrDefault(b => b.Role == a.Role) is not { } b || (a.Reach == TrailReach.Below && b.Reach != TrailReach.Below) || (a.Sight.Within(b.Sight) != a.Sight));
    }

    /// <summary>
    /// What a viewer sees of one session. <paramref name="roles"/> are the viewer's roles whose data scope covers the person, <paramref name="level"/> the distance to the person in the
    /// reporting line, the larger one of today and of the session's day (1: a direct report, null: not below the viewer on one of them). A line counts only as far as both the rules of today and the rules the session was recorded under
    /// allow it: showing less applies at once, and showing more never reaches back to days people had agreed to under a narrower notice.
    /// </summary>
    public static TrailSight Sight(IReadOnlyCollection<string> roles, int? level, IReadOnlyList<TrailViewer> today, IReadOnlyList<TrailViewer> then)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(today);
        ArgumentNullException.ThrowIfNull(then);
        var sight = default(TrailSight);
        foreach (var now in today.Where(l => roles.Contains(l.Role) && Reaches(l, level)))
        {
            if (then.FirstOrDefault(l => l.Role == now.Role) is { } earlier && Reaches(earlier, level))
            {
                sight = sight.With(now.Sight.Within(earlier.Sight));
            }
        }

        return sight;
    }

    public static bool Reaches(TrailViewer line, int? level)
    {
        ArgumentNullException.ThrowIfNull(line);
        return level is { } distance && (distance == 1 || line.Reach == TrailReach.Below);
    }

    /// <summary>The text key of a line, in whole sentences, for the notice, the person's own page and the approval: <c>hrm.trail.sees.&lt;reach&gt;.&lt;what&gt;</c>.</summary>
    public static string SentenceKey(TrailViewer line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var what = line.Times ? (line.Periods ? "all" : "times") : line.Route ? (line.Periods ? "route_periods" : "route") : "periods";
        return $"hrm.trail.sees.{line.Reach}.{what}";
    }
}
