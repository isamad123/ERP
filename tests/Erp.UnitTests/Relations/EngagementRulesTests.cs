using Erp.Hrm.Application.Relations;

namespace Erp.UnitTests.Relations;

/// <summary>The pure rules of anonymous results (slice S1.72c instalment 2, R-1550, R-1552; FR-HRM-ERL-06, -07).</summary>
public sealed class EngagementRulesTests
{
    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Theory] // X3, R-3351: closed under one number, read under another
    [InlineData(null, 0, 10, false)]
    [InlineData(null, 5, 5, true)]
    [InlineData(0, 5, 10, false)]
    [InlineData(6, 3, 6, true)]
    [InlineData(3, 8, 8, true)]
    [InlineData(6, 0, 10, false)]
    [InlineData(2, 2, 3, true)]
    public void X3_FR_HRM_ERL_06_the_stricter_of_the_two_numbers_holds_for_what_is_closed(int? atClose, int today, int floor, bool breakdown) =>
        Assert.Equal((floor, breakdown), EngagementRules.Kept(atClose, today));

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(5, 5)]
    public void FR_HRM_ERL_06_the_overall_floor_is_the_setting_never_under_three_and_ten_when_unset(int configured, int floor) =>
        Assert.Equal(floor, EngagementRules.OverallFloor(configured));

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public void FR_HRM_ERL_06_with_no_minimum_group_set_there_is_never_a_breakdown()
    {
        var shaped = EngagementRules.Shape([new SegmentCell("a", 50), new SegmentCell("b", 50)], 0);
        Assert.True(shaped.Suppressed);
        Assert.Empty(shaped.Shown);
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public void FR_HRM_ERL_06_cells_at_or_above_the_floor_are_shown_and_the_rest_are_pooled_only_when_the_pool_reaches_it()
    {
        var shaped = EngagementRules.Shape([new SegmentCell("a", 8), new SegmentCell("b", 3), new SegmentCell("c", 3)], 5);
        Assert.False(shaped.Suppressed);
        Assert.Equal(["a"], shaped.Shown.Select(c => c.Key));
        Assert.True(shaped.PoolShown);
        Assert.Equal(6, shaped.Pooled);
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public void FR_HRM_ERL_06_one_small_cell_would_be_found_by_subtraction_so_the_whole_breakdown_is_hidden()
    {
        var shaped = EngagementRules.Shape([new SegmentCell("a", 20), new SegmentCell("b", 4)], 5);
        Assert.True(shaped.Suppressed);
        Assert.Empty(shaped.Shown);
        Assert.False(shaped.PoolShown);
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public void FR_HRM_ERL_06_averages_and_percentages_are_exact_text()
    {
        Assert.Equal("3.33", EngagementRules.Average([3, 3, 4]));
        Assert.Null(EngagementRules.Average([]));
        Assert.Equal("33.3", EngagementRules.Percent(1, 3));
        Assert.Equal("0.0", EngagementRules.Percent(0, 0));
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public void FR_HRM_ERL_06_an_anonymous_row_is_stamped_with_the_start_of_the_utc_day()
    {
        var stamp = EngagementRules.DayStamp(new DateTimeOffset(2026, 12, 19, 14, 37, 12, TimeSpan.FromHours(5)));
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero), stamp);
    }

    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Theory]
    [InlineData(0, 10, false)]
    [InlineData(2, 1, false)]
    [InlineData(2, 2, true)]
    public void FR_HRM_NTF_13_a_reminder_is_due_only_when_the_interval_is_set_and_has_passed(int interval, int daysSince, bool due) =>
        Assert.Equal(due, EngagementRules.ReminderDue(interval, new DateOnly(2026, 12, 20), null, new DateOnly(2026, 12, 20).AddDays(-daysSince), 0));

    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Fact]
    public void FR_HRM_NTF_13_reminders_stop_after_five() =>
        Assert.False(EngagementRules.ReminderDue(1, new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 1), 5));
}
