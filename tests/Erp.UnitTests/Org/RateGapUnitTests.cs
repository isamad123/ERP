using Erp.Kernel.Application.Org;

namespace Erp.UnitTests.Org;

/// <summary>The rate gap report (slice S1.74d, FR-ADM-LOC-03, R-2080): hand-worked examples of the pure rules.</summary>
public sealed class RateGapUnitTests
{
    private static readonly HashSet<DateOnly> None = [];

    private static DateOnly D(int month, int day) => new(2026, month, day);

    [Fact]
    public void FR_ADM_LOC_03_a_daily_type_expects_every_day_and_neighbouring_gaps_are_one()
    {
        var expected = RateGapRules.Expected("day", null, None, D(3, 1), D(3, 7), D(12, 31));
        var (count, missing, gaps) = RateGapRules.Gaps(expected, new HashSet<DateOnly> { D(3, 1), D(3, 4), D(3, 7) }, D(1, 1));
        Assert.Equal((7, 4), (count, missing));
        Assert.Equal([(D(3, 2), D(3, 3)), (D(3, 5), D(3, 6))], gaps);
    }

    [Fact]
    public void FR_ADM_LOC_03_a_working_day_type_expects_its_weekdays_but_no_holiday_and_a_weekend_does_not_split_a_gap()
    {
        // 2026-03-02 is a Monday; Wednesday the 4th is a holiday.
        var expected = RateGapRules.Expected("working_day", "12345", new HashSet<DateOnly> { D(3, 4) }, D(3, 1), D(3, 10), D(12, 31)).ToList();
        Assert.Equal([D(3, 2), D(3, 3), D(3, 5), D(3, 6), D(3, 9), D(3, 10)], expected.Select(e => e.From));
        var (_, missing, gaps) = RateGapRules.Gaps(expected, new HashSet<DateOnly> { D(3, 2), D(3, 3), D(3, 5), D(3, 10) }, D(1, 1));
        Assert.Equal(2, missing);
        Assert.Equal([(D(3, 6), D(3, 9))], gaps);
        Assert.Equal([D(3, 1), D(3, 8)], RateGapRules.Expected("working_day", "7", None, D(3, 1), D(3, 10), D(12, 31)).Select(e => e.From)); // Sunday is 7
    }

    [Fact]
    public void FR_ADM_LOC_03_a_monthly_type_is_satisfied_by_a_rate_on_any_day_of_the_month()
    {
        var expected = RateGapRules.Expected("month", null, None, D(1, 20), D(4, 5), D(12, 31));
        var (count, missing, gaps) = RateGapRules.Gaps(expected, new HashSet<DateOnly> { D(1, 31), D(4, 1) }, D(1, 31));
        Assert.Equal((4, 2), (count, missing));
        Assert.Equal([(D(2, 1), D(3, 31))], gaps);
    }

    [Fact]
    public void FR_ADM_LOC_03_nothing_is_missing_before_a_pairs_first_rate()
    {
        var (count, missing, _) = RateGapRules.Gaps(RateGapRules.Expected("day", null, None, D(3, 1), D(3, 10), D(12, 31)), new HashSet<DateOnly> { D(3, 9), D(3, 10) }, D(3, 9));
        Assert.Equal((2, 0), (count, missing));
    }

    [Fact]
    public void FR_ADM_LOC_03_weekdays_are_kept_in_order_and_a_wrong_one_is_refused()
    {
        Assert.Equal("12345", RateGapRules.Weekdays([5, 1, 2, 2, 3, 4]));
        Assert.Null(RateGapRules.Weekdays([0]));
        Assert.Null(RateGapRules.Weekdays([8]));
        Assert.Null(RateGapRules.Weekdays([]));
        Assert.True(RateGapRules.IsClosed("religious"));
        Assert.False(RateGapRules.IsClosed("optional"));
    }

    [Fact]
    public void FR_ADM_LOC_03_L7_days_to_come_and_a_month_that_still_runs_are_not_missing_yet()
    {
        Assert.Equal([(D(3, 9), D(3, 9)), (D(3, 10), D(3, 10))], RateGapRules.Expected("day", null, None, D(3, 9), D(3, 31), D(3, 10)));
        Assert.Equal([(D(2, 1), D(2, 28))], RateGapRules.Expected("month", null, None, D(2, 1), D(3, 31), D(3, 30)));
        Assert.Equal(2, RateGapRules.Expected("month", null, None, D(2, 1), D(3, 31), D(3, 31)).Count());
        Assert.Empty(RateGapRules.Expected("day", null, None, D(4, 1), D(4, 30), D(3, 10)));
    }
}
