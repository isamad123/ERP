namespace Erp.Hrm.Application.Reports;

/// <summary>
/// The date rules of the birthdays and anniversaries report (slice S1.51a, FR-HRM-RPT-02): which month-and-day values fall in a window, and the next day a birthday or anniversary falls on.
/// Pure functions of dates (the company's today is passed in; no clock). 29 February is celebrated on 28 February in a year that has none.
/// </summary>
public static class CelebrationRules
{
    /// <summary>The month and day (MM-dd) of every day of the window; 29 February is also matched on 28 February of a year that has none.</summary>
    public static HashSet<string> MonthDays(DateOnly start, int days)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < days; i++)
        {
            var d = start.AddDays(i);
            set.Add(d.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            if (d is { Month: 2, Day: 28 } && !DateTime.IsLeapYear(d.Year))
            {
                set.Add("02-29");
            }
        }

        return set;
    }

    /// <summary>The first day on or after <paramref name="from"/> that the month and day of <paramref name="baseDate"/> fall on.</summary>
    public static DateOnly NextOccurrence(DateOnly baseDate, DateOnly from)
    {
        for (var year = from.Year; year <= from.Year + 1; year++)
        {
            var day = baseDate is { Month: 2, Day: 29 } && !DateTime.IsLeapYear(year) ? 28 : baseDate.Day;
            var candidate = new DateOnly(year, baseDate.Month, day);
            if (candidate >= from)
            {
                return candidate;
            }
        }

        return new DateOnly(from.Year + 1, baseDate.Month, baseDate.Month == 2 && baseDate.Day == 29 && !DateTime.IsLeapYear(from.Year + 1) ? 28 : baseDate.Day);
    }
}
