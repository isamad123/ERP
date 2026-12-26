namespace Erp.Kernel.Application.Org;

/// <summary>
/// The rate gap report's pure rules (slice S1.74d, FR-ADM-LOC-03, R-2080). A rate type says how often a rate is expected; a gap is an expected interval without a rate in force. Nothing is filled in or carried
/// forward: the report only says what is missing.
/// </summary>
public static class RateGapRules
{
    public const string Day = "day";
    public const string WorkingDay = "working_day";
    public const string Month = "month";

    /// <summary>The longest period one report covers.</summary>
    public const int MaxDays = 366;

    /// <summary>Holidays of these kinds expect no rate; optional and restricted ones are ordinary days for most people, so they do.</summary>
    private static readonly string[] ClosedKinds = ["public", "religious"];

    public static bool IsClosed(string holidayKind) => ClosedKinds.Contains(holidayKind, StringComparer.Ordinal);

    /// <summary>The weekdays as they are stored: their digits in order, without repeats; null when one is not 1 (Monday) to 7 (Sunday) or there is none.</summary>
    public static string? Weekdays(IReadOnlyList<int>? days) =>
        days is { Count: > 0 } && days.All(d => d is >= 1 and <= 7) ? string.Concat(days.Distinct().Order()) : null;

    /// <summary>
    /// The expected intervals between two dates, both included, each as its first and last day. A month that is only partly inside the period is expected whole. An interval that is not over on
    /// <paramref name="today"/> can still get its rate, so it is not expected yet; today itself is.
    /// </summary>
    public static IEnumerable<(DateOnly From, DateOnly To)> Expected(string interval, string? weekdays, IReadOnlySet<DateOnly> closed, DateOnly from, DateOnly to, DateOnly today) =>
        All(interval, weekdays, closed, from, to < today ? to : today).Where(e => e.To <= today);

    private static IEnumerable<(DateOnly From, DateOnly To)> All(string interval, string? weekdays, IReadOnlySet<DateOnly> closed, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(closed);
        if (interval == Month)
        {
            for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
            {
                yield return (month, month.AddMonths(1).AddDays(-1));
            }

            yield break;
        }

        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (interval == Day || ((weekdays ?? string.Empty).Contains((char)('0' + (day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek))) && !closed.Contains(day)))
            {
                yield return (day, day);
            }
        }
    }

    /// <summary>
    /// The gaps of one currency pair, neighbours joined into one range, and how many intervals were expected. A pair is expected from the interval of its first rate on: before that nobody kept it.
    /// </summary>
    public static (int Expected, int Missing, IReadOnlyList<(DateOnly From, DateOnly To)> Gaps) Gaps(IEnumerable<(DateOnly From, DateOnly To)> expected, IReadOnlySet<DateOnly> rates, DateOnly firstRate)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(rates);
        int count = 0, missing = 0;
        var gaps = new List<(DateOnly From, DateOnly To)>();
        var open = false;
        foreach (var (from, to) in expected.Where(e => e.To >= firstRate))
        {
            count++;
            var has = false;
            for (var day = from; day <= to && !has; day = day.AddDays(1))
            {
                has = rates.Contains(day);
            }

            if (has)
            {
                open = false;
                continue;
            }

            missing++;
            if (open)
            {
                gaps[^1] = (gaps[^1].From, to); // the next expected interval is missing too; days between that expect no rate do not end a gap
            }
            else
            {
                gaps.Add((from, to));
            }

            open = true;
        }

        return (count, missing, gaps);
    }
}
