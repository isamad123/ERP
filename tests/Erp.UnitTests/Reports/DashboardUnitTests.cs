using Erp.Hrm.Application.Reports;

namespace Erp.UnitTests.Reports;

/// <summary>Pure rules of the HR dashboard tiles (slice S1.51b, FR-HRM-RPT-01): attrition with its formula, the month buckets, the age bands and the date limits of an age.</summary>
public sealed class DashboardUnitTests
{
    private static readonly string[] ExpectedMonths = ["2026-11", "2026-12", "2027-01", "2027-02"];

    [Theory]
    [InlineData(5, 100, 100, "5.00")]
    [InlineData(1, 4, 4, "25.00")]
    [InlineData(3, 10, 20, "20.00")]
    [InlineData(1, 3, 0, "66.67")]
    [InlineData(0, 10, 10, "0.00")]
    public void FR_HRM_RPT_01_attrition_is_leavers_over_the_average_of_opening_and_closing_headcount_rounded_to_two_decimals(long leavers, long opening, long closing, string expected)
    {
        var figures = DashboardRules.Attrition(leavers, opening, closing);
        Assert.Equal(expected, figures.RatePercent);
        Assert.Equal((opening + closing) / 2m, figures.Average);
    }

    [Fact]
    public void FR_HRM_RPT_01_attrition_has_no_rate_when_nobody_is_employed_at_either_end()
    {
        var figures = DashboardRules.Attrition(2, 0, 0);
        Assert.Null(figures.RatePercent);
        Assert.Equal(0m, figures.Average);
    }

    [Fact]
    public void FR_HRM_RPT_01_months_cover_the_period_with_the_first_and_last_clipped_and_a_backwards_period_has_none()
    {
        var months = DashboardRules.Months(new DateOnly(2026, 11, 20), new DateOnly(2027, 2, 10));
        Assert.Equal(ExpectedMonths, months.Select(m => m.Month));
        Assert.Equal(new DateOnly(2026, 11, 20), months[0].From);
        Assert.Equal(new DateOnly(2026, 11, 30), months[0].To);
        Assert.Equal(new DateOnly(2027, 1, 1), months[2].From);
        Assert.Equal(new DateOnly(2027, 1, 31), months[2].To);
        Assert.Equal(new DateOnly(2027, 2, 10), months[3].To);
        Assert.Empty(DashboardRules.Months(new DateOnly(2027, 1, 2), new DateOnly(2027, 1, 1)));
        Assert.Equal(12, DashboardRules.Months(DashboardRules.DefaultFrom(new DateOnly(2026, 12, 2)), new DateOnly(2026, 12, 2)).Count);
        Assert.Equal(new DateOnly(2026, 1, 1), DashboardRules.DefaultFrom(new DateOnly(2026, 12, 2)));
    }

    [Fact]
    public void FR_HRM_RPT_01_the_age_bands_are_continuous_from_the_youngest_to_an_open_top()
    {
        var bands = DashboardRules.AgeBands;
        Assert.Null(bands[0].From);
        Assert.Null(bands[^1].To);
        for (var i = 1; i < bands.Count; i++)
        {
            Assert.Equal(bands[i - 1].To + 1, bands[i].From); // no gap and no overlap between neighbours
        }
    }

    [Theory]
    [InlineData("2000-06-15", "2026-06-15", 26)]
    [InlineData("2000-06-15", "2026-06-14", 25)]
    [InlineData("2000-02-29", "2026-02-28", 25)] // a 29 February birth turns a year older on 1 March in a common year
    [InlineData("2000-02-29", "2026-03-01", 26)]
    public void FR_HRM_RPT_01_age_limits_as_dates_of_birth_agree_with_the_age_on_the_day(string born, string day, int age)
    {
        var birth = DateOnly.Parse(born, System.Globalization.CultureInfo.InvariantCulture);
        var on = DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(age, DashboardRules.AgeOn(birth, on));

        // At least that old: born on or before the limit; at most that old: born on or after the limit.
        Assert.True(birth <= DashboardRules.BornOnOrBefore(on, age));
        Assert.True(birth > DashboardRules.BornOnOrBefore(on, age + 1));
        Assert.True(birth >= DashboardRules.BornOnOrAfter(on, age));
        Assert.True(birth < DashboardRules.BornOnOrAfter(on, age - 1));
    }
}
