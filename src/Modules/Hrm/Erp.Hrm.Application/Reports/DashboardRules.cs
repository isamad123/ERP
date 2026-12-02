using System.Globalization;

namespace Erp.Hrm.Application.Reports;

/// <summary>The attrition figures of a period with the formula's parts shown (slice S1.51b, ruling Q2): leavers divided by the average of the opening and the closing headcount.</summary>
public sealed record AttritionFigures(long Leavers, long Opening, long Closing, decimal Average, string? RatePercent);

/// <summary>One calendar month of the joiners and leavers tile: its first and last day clipped to the period asked.</summary>
public sealed record MonthBucket(string Month, DateOnly From, DateOnly To);

/// <summary>An age band: both ends included in whole years of age on the as-of day; an open end is null.</summary>
public sealed record AgeBand(int? From, int? To);

/// <summary>
/// Pure rules of the HR dashboard tiles (slice S1.51b, FR-HRM-RPT-01): attrition, the month buckets, the age bands and the date limits that turn an age into a date-of-birth comparison the
/// database can answer. No statutory value: the bands are a display grouping, not a rule of law or policy (R-434).
/// </summary>
public static class DashboardRules
{
    /// <summary>Age bands of the demographics tile, youngest first, the last open at the top (display grouping).</summary>
    public static IReadOnlyList<AgeBand> AgeBands { get; } = [new(null, 24), new(25, 34), new(35, 44), new(45, 54), new(55, null)];

    /// <summary>
    /// Leavers over the average of the opening and the closing headcount, as a percentage with two decimals (half away from zero); null when the average is zero.
    /// Q2: "leavers in period divided by average of opening and closing headcount, shown on the tile".
    /// </summary>
    public static AttritionFigures Attrition(long leavers, long opening, long closing)
    {
        var average = (opening + closing) / 2m;
        string? rate = average == 0m
            ? null
            : Math.Round(leavers * 100m / average, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
        return new AttritionFigures(leavers, opening, closing, average, rate);
    }

    /// <summary>The months from the one holding <paramref name="from"/> to the one holding <paramref name="to"/>, the first and last clipped to the period.</summary>
    public static IReadOnlyList<MonthBucket> Months(DateOnly from, DateOnly to)
    {
        var list = new List<MonthBucket>();
        if (to < from)
        {
            return list;
        }

        var cursor = new DateOnly(from.Year, from.Month, 1);
        while (cursor <= to)
        {
            var last = cursor.AddMonths(1).AddDays(-1);
            list.Add(new MonthBucket(cursor.ToString("yyyy-MM", CultureInfo.InvariantCulture), cursor < from ? from : cursor, last > to ? to : last));
            cursor = cursor.AddMonths(1);
        }

        return list;
    }

    /// <summary>The first day of the month 11 months before the one holding <paramref name="today"/> (the default period: twelve months ending today).</summary>
    public static DateOnly DefaultFrom(DateOnly today) => new DateOnly(today.Year, today.Month, 1).AddMonths(-11);

    /// <summary>
    /// The latest date of birth of a person who has reached <paramref name="years"/> on <paramref name="asOf"/> (a person born on this day or earlier is at least that old).
    /// A person born on 29 February has reached the age on 1 March in a common year.
    /// </summary>
    public static DateOnly BornOnOrBefore(DateOnly asOf, int years) => asOf.AddYears(-years);

    /// <summary>The earliest date of birth of a person who is at most <paramref name="years"/> on <paramref name="asOf"/> (one more year and a day later they would be older).</summary>
    public static DateOnly BornOnOrAfter(DateOnly asOf, int years) => BornOnOrBefore(asOf, years + 1).AddDays(1); // the complement of "at least one year older", so the two limits can never disagree

    /// <summary>The whole years of age on a day, by the same limits the database filters use (a 29 February birth turns a year older on 1 March in a common year).</summary>
    public static int AgeOn(DateOnly birth, DateOnly day)
    {
        var age = day.Year - birth.Year;
        return birth > BornOnOrBefore(day, age) ? age - 1 : age;
    }
}
