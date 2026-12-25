using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Trails;

/// <summary>Why the server refuses a point (R-1938); the answer to the phone counts them by these words.</summary>
public static class TrailRefusals
{
    public const string Future = "future";
    public const string OutsideSession = "outside_session";
    /// <summary>The company did not record at that moment (R-2010).</summary>
    public const string Off = "off";

    public const string NotAllowed = "not_allowed";
    public const string Break = "break";
    public const string Pause = "pause";
    public const string Accuracy = "accuracy";
    public const string Duplicate = "duplicate";
    public const string TooSoon = "too_soon";
    public const string NotMoved = "not_moved";
    public const string DailyLimit = "daily_limit";
    public const string Expired = "expired";

    /// <summary>A pause the company does not allow, or one too many or too long: kept as a plain gap, never as a pause (R-1939).</summary>
    public const string PauseNotAllowed = "pause_not_allowed";
}

/// <summary>A point as the phone sent it, its time already in the server's time.</summary>
public sealed record TrailCapture(DateTimeOffset At, GeoPoint Position, decimal AccuracyM, bool Mock);

/// <summary>A gap as the phone sent it, its times already in the server's time.</summary>
public sealed record TrailGapReport(string Kind, DateTimeOffset From, DateTimeOffset To);

/// <summary>Everything a batch is judged by (R-1938): nothing in it comes from the phone.</summary>
public sealed record TrailBatchFacts(
    TrailSpan Session,
    DateTimeOffset ReceivedAt,
    IReadOnlyList<TrailSpan> SwitchedOn,
    IReadOnlyList<TrailSpan> Assigned,
    IReadOnlyList<TrailSpan> Consented,
    IReadOnlyList<TrailSpan> Breaks,
    IReadOnlyList<TrailSpan> Pauses,
    TrailRecording Rules,
    int StoredToday,
    IReadOnlyCollection<DateTimeOffset> StoredTimes,
    TrailCapture? LastBefore,
    bool Expired);

/// <summary>What became of a batch: the points to store, in time order, and the refusals by reason.</summary>
public sealed record TrailBatchVerdict(IReadOnlyList<TrailCapture> Stored, IReadOnlyDictionary<string, int> Refused);

/// <summary>What became of the reported gaps: those to store (cut to the session), the pauses among them, and the refusals.</summary>
public sealed record TrailGapVerdict(IReadOnlyList<TrailGapReport> Stored, IReadOnlyList<TrailSpan> Pauses, IReadOnlyDictionary<string, int> Refused, DateTimeOffset? PermissionLostAt);

/// <summary>
/// The verdict on what a phone sends (slice S1.81b, CR-199 Part B; R-1938, R-1939). Pure: the distance is given in, so no position leaves the caller. The phone is never trusted for authority:
/// every point is judged against the session, the assignment, the consent and the company's rules as the server knows them.
/// </summary>
public static class TrailPointRules
{
    public const int MaxPoints = 500;
    public const int MaxGaps = 100;

    public static TrailBatchVerdict Judge(IEnumerable<TrailCapture> points, TrailBatchFacts facts, Func<GeoPoint, GeoPoint, decimal> distanceM)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(distanceM);
        var stored = new List<TrailCapture>();
        var refused = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var times = new SortedSet<DateTimeOffset>(facts.StoredTimes);
        var interval = TimeSpan.FromMinutes(facts.Rules.SampleIntervalMinutes);
        foreach (var point in points.OrderBy(p => p.At))
        {
            var last = stored.Count > 0 ? stored[^1] : facts.LastBefore is { } b && b.At < point.At ? b : null;
            var reason = Refusal(point, facts, times, interval, last, stored.Count, distanceM);
            if (reason is null)
            {
                stored.Add(point);
                times.Add(point.At);
            }
            else
            {
                refused[reason] = refused.GetValueOrDefault(reason) + 1;
            }
        }

        return new TrailBatchVerdict(stored, refused);
    }

    private static string? Refusal(TrailCapture p, TrailBatchFacts f, SortedSet<DateTimeOffset> times, TimeSpan interval, TrailCapture? last, int storedNow, Func<GeoPoint, GeoPoint, decimal> distanceM)
    {
        if (p.At > f.ReceivedAt)
        {
            return TrailRefusals.Future;
        }

        if (!f.Session.Holds(p.At))
        {
            return TrailRefusals.OutsideSession;
        }

        if (!f.SwitchedOn.Any(s => s.Holds(p.At)))
        {
            return TrailRefusals.Off;
        }

        if (!f.Assigned.Any(s => s.Holds(p.At)) || !f.Consented.Any(s => s.Holds(p.At)))
        {
            return TrailRefusals.NotAllowed;
        }

        if (f.Breaks.Any(s => s.Holds(p.At)))
        {
            return TrailRefusals.Break;
        }

        if (f.Pauses.Any(s => s.Holds(p.At)))
        {
            return TrailRefusals.Pause;
        }

        if (f.Expired)
        {
            return TrailRefusals.Expired;
        }

        if (p.AccuracyM > f.Rules.AccuracyCeilingM)
        {
            return TrailRefusals.Accuracy;
        }

        if (times.Contains(p.At))
        {
            return TrailRefusals.Duplicate;
        }

        if (times.GetViewBetween(p.At - interval, p.At + interval).Any(t => (t - p.At).Duration() < interval))
        {
            return TrailRefusals.TooSoon;
        }

        if (f.StoredToday + storedNow >= f.Rules.MaxPointsPerDay)
        {
            return TrailRefusals.DailyLimit;
        }

        return last is not null && f.Rules.MinMovementM > 0 && distanceM(last.Position, p.Position) < f.Rules.MinMovementM ? TrailRefusals.NotMoved : null;
    }

    /// <summary>
    /// The reported gaps cut to the session (R-1939). A pause counts only while the company allows one, within its number a day and its length; any other is stored as "the app stopped" and
    /// counted as refused, so the record never shows a pause that was not allowed. The phone's location permission taken away ends the session at that instant (R-1937).
    /// </summary>
    public static TrailGapVerdict Gaps(IEnumerable<TrailGapReport> gaps, TrailSpan session, DateTimeOffset receivedAt, TrailRecording rules, int pausesToday)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        ArgumentNullException.ThrowIfNull(rules);
        var stored = new List<TrailGapReport>();
        var pauses = new List<TrailSpan>();
        var refused = new SortedDictionary<string, int>(StringComparer.Ordinal);
        DateTimeOffset? lost = null;
        foreach (var gap in gaps.OrderBy(g => g.From))
        {
            var from = gap.From < session.From ? session.From : gap.From;
            var end = session.To < receivedAt ? session.To : receivedAt;
            var to = gap.To > end ? end : gap.To;
            if (from >= session.To || to < from)
            {
                refused[TrailRefusals.OutsideSession] = refused.GetValueOrDefault(TrailRefusals.OutsideSession) + 1;
                continue;
            }

            var kind = gap.Kind;
            if (kind == TrailGapKinds.Pause)
            {
                if (rules.PauseAllowed && pausesToday + pauses.Count < rules.PausesPerDay && gap.To - gap.From <= TimeSpan.FromMinutes(rules.PauseMaxMinutes ?? 0))
                {
                    pauses.Add(new TrailSpan(from, to));
                }
                else
                {
                    refused[TrailRefusals.PauseNotAllowed] = refused.GetValueOrDefault(TrailRefusals.PauseNotAllowed) + 1;
                    kind = TrailGapKinds.AppStopped;
                }
            }
            else if (kind == TrailGapKinds.PermissionOff && lost is null)
            {
                lost = from;
            }

            stored.Add(new TrailGapReport(kind, from, to));
        }

        return new TrailGapVerdict(stored, pauses, refused, lost);
    }

    /// <summary>The distance between two drawn points of a route shown without times (<see cref="Route"/>).</summary>
    public const decimal RouteStepM = 100m;

    /// <summary>
    /// The way as a supervisor sees it together with the time at each place (R-1949): stretches of positions rounded to four decimals (about eleven metres), broken wherever a gap or a break lies
    /// between two points, with standing still drawn once.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<GeoPoint>> Line(IEnumerable<(DateTimeOffset At, GeoPoint Position)> points, IReadOnlyCollection<TrailSpan> interruptions) =>
        [.. Stretches(points, interruptions).Select(s => Drawn(s))];

    /// <summary>
    /// The way for a role that may see the route and not the times (R-1949): each stretch is drawn again with a point every <see cref="RouteStepM"/> along it, so neither the number of points nor
    /// their distance tells when the person was where. <paramref name="distanceM"/> is the distance of two positions in metres.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<GeoPoint>> Route(IEnumerable<(DateTimeOffset At, GeoPoint Position)> points, IReadOnlyCollection<TrailSpan> interruptions, Func<GeoPoint, GeoPoint, decimal> distanceM)
    {
        ArgumentNullException.ThrowIfNull(distanceM);
        return [.. Stretches(points, interruptions).Select(s => Drawn(Even(s, distanceM)))];
    }

    private static List<GeoPoint> Even(List<GeoPoint> way, Func<GeoPoint, GeoPoint, decimal> distanceM)
    {
        var even = new List<GeoPoint> { way[0] };
        var left = RouteStepM; // to the next drawn point
        for (var i = 1; i < way.Count; i++)
        {
            var (from, to) = (way[i - 1], way[i]);
            var length = distanceM(from, to);
            var at = left;
            for (; at <= length; at += RouteStepM)
            {
                var share = at / length;
                even.Add(new GeoPoint(from.Latitude + ((to.Latitude - from.Latitude) * share), from.Longitude + ((to.Longitude - from.Longitude) * share)));
            }

            left = at - length;
        }

        even.Add(way[^1]);
        return even;
    }

    private static List<GeoPoint> Drawn(List<GeoPoint> way)
    {
        var drawn = new List<GeoPoint>();
        foreach (var p in way)
        {
            var rounded = Rounded(p);
            if (drawn.Count == 0 || drawn[^1] != rounded)
            {
                drawn.Add(rounded);
            }
        }

        return drawn;
    }

    /// <summary>A position as a supervisor sees it: four decimals, about eleven metres.</summary>
    public static GeoPoint Rounded(GeoPoint p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(Math.Round(p.Latitude, 4, MidpointRounding.AwayFromZero), Math.Round(p.Longitude, 4, MidpointRounding.AwayFromZero));
    }

    private static List<List<GeoPoint>> Stretches(IEnumerable<(DateTimeOffset At, GeoPoint Position)> points, IReadOnlyCollection<TrailSpan> interruptions)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(interruptions);
        var stretches = new List<List<GeoPoint>>();
        DateTimeOffset? before = null;
        foreach (var (at, position) in points.OrderBy(p => p.At))
        {
            if (before is not { } b || interruptions.Any(i => i.From < at && i.To > b))
            {
                stretches.Add([]);
            }

            stretches[^1].Add(position);
            before = at;
        }

        return stretches;
    }
}
