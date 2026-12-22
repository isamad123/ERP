using Erp.Kernel.Application.Itg;

namespace Erp.UnitTests.Itg;

/// <summary>Scheduled report delivery (slice S1.74b2, FR-ADM-OPS-10): the pure rules of times and failure counting.</summary>
public sealed class ReportScheduleUnitTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private static DateTimeOffset Utc(int y, int m, int d, int h, int min) => new(y, m, d, h, min, 0, TimeSpan.Zero);

    [Fact]
    public void FR_ADM_OPS_10_a_daily_schedule_runs_at_its_wall_clock_time_in_its_own_zone()
    {
        // 08:00 in Karachi (UTC+5) is 03:00 UTC.
        Assert.Equal(Utc(2027, 3, 10, 3, 0), ReportScheduleRules.NextRun("daily", "08:00", null, null, Karachi, Utc(2027, 3, 9, 12, 0)));
        Assert.Equal(Utc(2027, 3, 10, 3, 0), ReportScheduleRules.NextRun("daily", "08:00", null, null, Karachi, Utc(2027, 3, 9, 3, 0)));
        Assert.Equal(Utc(2027, 3, 9, 3, 0), ReportScheduleRules.NextRun("daily", "08:00", null, null, Karachi, Utc(2027, 3, 9, 2, 59)));
    }

    [Fact]
    public void FR_ADM_OPS_10_a_weekly_schedule_names_a_weekday_from_monday_1_to_sunday_7()
    {
        // 2027-03-10 is a Wednesday.
        Assert.Equal(Utc(2027, 3, 15, 3, 0), ReportScheduleRules.NextRun("weekly", "08:00", 1, null, Karachi, Utc(2027, 3, 10, 12, 0)));
        Assert.Equal(Utc(2027, 3, 14, 3, 0), ReportScheduleRules.NextRun("weekly", "08:00", 7, null, Karachi, Utc(2027, 3, 10, 12, 0)));
        Assert.Equal(Utc(2027, 3, 10, 3, 0), ReportScheduleRules.NextRun("weekly", "08:00", 3, null, Karachi, Utc(2027, 3, 9, 12, 0)));
    }

    [Fact]
    public void FR_ADM_OPS_10_a_monthly_schedule_uses_a_day_from_1_to_28_so_every_month_has_it()
    {
        Assert.Equal(Utc(2027, 4, 5, 3, 0), ReportScheduleRules.NextRun("monthly", "08:00", null, 5, Karachi, Utc(2027, 3, 10, 12, 0)));
        Assert.Equal(Utc(2027, 3, 28, 3, 0), ReportScheduleRules.NextRun("monthly", "08:00", null, 28, Karachi, Utc(2027, 3, 10, 12, 0)));
        Assert.Equal(Utc(2028, 1, 1, 3, 0), ReportScheduleRules.NextRun("monthly", "08:00", null, 1, Karachi, Utc(2027, 12, 20, 12, 0)));
    }

    [Theory]
    [InlineData("daily", "08:00", null, null, null)]
    [InlineData("weekly", "08:00", 3, null, null)]
    [InlineData("monthly", "23:59", null, 28, null)]
    [InlineData("hourly", "08:00", null, null, "frequency")]
    [InlineData("daily", "8am", null, null, "run_time")]
    [InlineData("daily", "24:00", null, null, "run_time")]
    [InlineData("weekly", "08:00", 0, null, "weekday")]
    [InlineData("weekly", "08:00", null, null, "weekday")]
    [InlineData("monthly", "08:00", null, 29, "month_day")]
    public void FR_ADM_OPS_10_the_timing_fields_are_checked(string frequency, string time, int? weekday, int? day, string? problem) =>
        Assert.Equal(problem, ReportScheduleRules.TimingProblem(frequency, time, weekday, day));

    [Fact]
    public void FR_ADM_OPS_10_three_failed_runs_in_a_row_pause_a_schedule_and_a_delivered_run_starts_the_count_again()
    {
        Assert.Equal((1, false), ReportScheduleRules.AfterRun(0, false, 3));
        Assert.Equal((2, false), ReportScheduleRules.AfterRun(1, false, 3));
        Assert.Equal((3, true), ReportScheduleRules.AfterRun(2, false, 3));
        Assert.Equal((0, false), ReportScheduleRules.AfterRun(2, true, 3));
    }
}
