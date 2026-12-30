namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// The dates of a copied roster and the day each of its days is copied from (G25, R-3784; FR-HRM-ATT-07). A roster of whole calendar months is copied to the same number of whole months, so January goes to
/// February and April to the whole of May; any other roster keeps its number of days. Pure; the page shows the same dates before it asks (<c>rosters-model.ts</c>).
/// </summary>
public static class RosterPeriods
{
    /// <summary>The roster begins on the first and ends on the last day of a month.</summary>
    public static bool WholeMonths(DateOnly start, DateOnly end) => start.Day == 1 && end >= start && end.AddDays(1).Day == 1;

    /// <summary>First and last day of the copy: the period after the roster, or the one that begins on <paramref name="from"/>.</summary>
    public static (DateOnly Start, DateOnly End) Next(DateOnly start, DateOnly end, DateOnly? from = null)
    {
        var first = from ?? end.AddDays(1);
        if (WholeMonths(start, end) && first.Day == 1)
        {
            var months = ((end.Year - start.Year) * 12) + end.Month - start.Month + 1;
            return (first, first.AddMonths(months).AddDays(-1));
        }

        return (first, first.AddDays(end.DayNumber - start.DayNumber));
    }

    /// <summary>
    /// The day of the old roster (counted from 0) that day <paramref name="index"/> of the copy takes its shift from. A day the copy has more takes the day a week before it, again and again until it lies in the
    /// old roster; in one shorter than a week the days simply repeat.
    /// </summary>
    public static int SourceDay(int index, int sourceDays)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceDays);
        return index < sourceDays ? index
            : sourceDays < 7 ? index % sourceDays
            : index - (7 * ((index - sourceDays + 7) / 7));
    }

    /// <summary>Days joined to stretches of days that follow each other, each at most <paramref name="longest"/> days: what is worked out again names no day that did not change.</summary>
    public static IReadOnlyList<(DateOnly First, DateOnly Last)> Stretches(IEnumerable<DateOnly> days, int longest)
    {
        ArgumentNullException.ThrowIfNull(days);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(longest);
        var result = new List<(DateOnly First, DateOnly Last)>();
        foreach (var day in days.Distinct().Order())
        {
            if (result.Count > 0 && result[^1].Last.AddDays(1) == day && day.DayNumber - result[^1].First.DayNumber < longest)
            {
                result[^1] = (result[^1].First, day);
            }
            else
            {
                result.Add((day, day));
            }
        }

        return result;
    }
}
