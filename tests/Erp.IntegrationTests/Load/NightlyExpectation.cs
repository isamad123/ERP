using Erp.Hrm.Application.Attendance;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// How many day results the nightly attendance run stores for the last two days (R-586). The engine stores a day only once its owned range has ended
/// (<see cref="DayRules.OwnedRange"/>: midnight, or the shift's end plus the window when that reaches past it), so the count depends on the local
/// time of day the run happens (a night shift's day ends the next morning) and on the plan of each day (a weekly off ends at midnight), never on the
/// wall-clock weekday as such. The expectation is derived from the roster lines and the shifts of the synthetic customer and the harness clock.
/// </summary>
internal static class NightlyExpectation
{
    /// <summary>One roster line shape of the nightly range: its date, the shift times (none for a weekly off) and how many employments have it.</summary>
    internal sealed record Line(DateOnly Date, TimeOnly? Start, TimeOnly? End, bool CrossesMidnight, long Count);

    /// <summary>True when the engine stores this day at <paramref name="nowLocal"/> (company local time): its owned range has ended.</summary>
    public static bool Stored(Line line, int windowMinutes, DateTime nowLocal)
    {
        ArgumentNullException.ThrowIfNull(line);
        var shift = line.Start is { } s && line.End is { } e
            ? new DayShift(Guid.Empty, "load", "fixed", s, e, null, null, line.CrossesMidnight, 0)
            : null;
        var (_, to) = DayRules.OwnedRange(line.Date, shift, windowMinutes, null, windowMinutes);
        return nowLocal >= to;
    }

    public static long Expected(IEnumerable<Line> lines, int windowMinutes, DateTime nowLocal)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Where(l => Stored(l, windowMinutes, nowLocal)).Sum(l => l.Count);
    }

    /// <summary>Reads the lines from the aggregate the scenario's query returns: <c>date|start|end|crosses|count</c> separated by semicolons (empty times for a weekly off).</summary>
    public static List<Line> Parse(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : [.. text.Split(';').Select(part =>
            {
                var f = part.Split('|');
                return new Line(
                    DateOnly.ParseExact(f[0], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    f[1].Length == 0 ? null : TimeOnly.ParseExact(f[1], "HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    f[2].Length == 0 ? null : TimeOnly.ParseExact(f[2], "HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    f[3] == "true",
                    long.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture));
            })];
}
