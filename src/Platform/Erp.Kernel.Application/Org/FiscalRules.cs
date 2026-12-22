namespace Erp.Kernel.Application.Org;

/// <summary>One period of a generated fiscal year.</summary>
public sealed record FiscalPeriodPlan(int Number, bool IsAdjustment, DateOnly StartsOn, DateOnly EndsOn);

/// <summary>
/// The periods of a fiscal year (FR-KRN-ORG-05, R-1705). Monthly: twelve calendar months from the first day of the start month. Week based: 4-4-5, 4-5-4 and 5-4-4
/// give twelve periods of 52 weeks by quarter, <c>thirteen_periods</c> gives thirteen periods of four weeks; a 53-week year adds its week to the last period.
/// Adjustment periods are numbered after the last regular one and are the last day of the year.
/// </summary>
public static class FiscalRules
{
    public const string Monthly = "monthly";

    public static IReadOnlyList<string> Patterns { get; } = [Monthly, "four_four_five", "four_five_four", "five_four_four", "thirteen_periods"];

    /// <summary>Null when the start date does not fit the calendar (or a monthly year asks for a 53rd week).</summary>
    public static IReadOnlyList<FiscalPeriodPlan>? Generate(string pattern, int startMonth, int adjustmentPeriods, DateOnly startsOn, bool fiftyThreeWeeks)
    {
        var periods = new List<FiscalPeriodPlan>();
        if (pattern == Monthly)
        {
            if (fiftyThreeWeeks || startsOn.Day != 1 || startsOn.Month != startMonth)
            {
                return null;
            }

            for (var i = 0; i < 12; i++)
            {
                var from = startsOn.AddMonths(i);
                periods.Add(new(i + 1, false, from, from.AddMonths(1).AddDays(-1)));
            }
        }
        else
        {
            var first = new DateOnly(startsOn.Year, startMonth, 1);
            if (!new[] { first, first.AddYears(-1), first.AddYears(1) }.Any(f => Math.Abs(startsOn.DayNumber - f.DayNumber) <= 7))
            {
                return null;
            }

            int[] weeks = pattern switch
            {
                "four_four_five" => [4, 4, 5, 4, 4, 5, 4, 4, 5, 4, 4, 5],
                "four_five_four" => [4, 5, 4, 4, 5, 4, 4, 5, 4, 4, 5, 4],
                "five_four_four" => [5, 4, 4, 5, 4, 4, 5, 4, 4, 5, 4, 4],
                _ => [4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4],
            };
            var day = startsOn;
            for (var i = 0; i < weeks.Length; i++)
            {
                var length = (weeks[i] + (fiftyThreeWeeks && i == weeks.Length - 1 ? 1 : 0)) * 7;
                periods.Add(new(i + 1, false, day, day.AddDays(length - 1)));
                day = day.AddDays(length);
            }
        }

        var last = periods[^1];
        for (var a = 1; a <= adjustmentPeriods; a++)
        {
            periods.Add(new(last.Number + a, true, last.EndsOn, last.EndsOn));
        }

        return periods;
    }

    /// <summary>future to open, open to soft-closed, soft-closed back to open or on to closed; a closed period is final (R-1705).</summary>
    public static bool MayMove(string from, string to) => (from, to) is ("future", "open") or ("open", "soft_closed") or ("soft_closed", "open") or ("soft_closed", "closed");
}
