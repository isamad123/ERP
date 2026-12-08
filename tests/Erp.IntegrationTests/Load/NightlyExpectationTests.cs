namespace Erp.IntegrationTests.Load;

/// <summary>R-586: the load test's expected nightly days follow the plan and the local time, so the scenario passes on any weekday at any hour.</summary>
public sealed class NightlyExpectationTests
{
    private const int Window = 120;

    private static NightlyExpectation.Line Day(DateOnly d, string? start, string? end, bool crosses, long n) =>
        new(d, start is null ? null : TimeOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture), end is null ? null : TimeOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture), crosses, n);

    [Fact]
    public void S152_R_586_expected_days_are_exact_for_every_weekday_and_hour()
    {
        // Three shifts (06:00-14:00, 14:00-22:00, 22:00-06:00), Sunday off, 100 people each, the last two days before "today".
        for (var weekday = 0; weekday < 7; weekday++)
        {
            var today = new DateOnly(2026, 12, 7).AddDays(weekday); // 2026-12-07 is a Monday
            for (var minute = 0; minute < 24 * 60; minute += 5)
            {
                var now = today.ToDateTime(TimeOnly.MinValue).AddMinutes(minute);
                var lines = new List<NightlyExpectation.Line>();
                long expected = 0;
                foreach (var d in new[] { today.AddDays(-2), today.AddDays(-1) })
                {
                    if (d.DayOfWeek == DayOfWeek.Sunday)
                    {
                        lines.Add(Day(d, null, null, false, 300));
                        expected += 300; // a weekly off ends at midnight: always stored
                        continue;
                    }

                    lines.Add(Day(d, "06:00:00", "14:00:00", false, 100));
                    lines.Add(Day(d, "14:00:00", "22:00:00", false, 100));
                    lines.Add(Day(d, "22:00:00", "06:00:00", true, 100));
                    expected += 200; // day and evening shift end by 00:00 of the next day (22:00 plus the window reaches 00:00)
                    var nightEnds = d.AddDays(1).ToDateTime(new TimeOnly(6, 0)).AddMinutes(Window);
                    expected += now >= nightEnds ? 100 : 0;
                }

                Assert.Equal(expected, NightlyExpectation.Expected(lines, Window, now));
            }
        }
    }

    [Fact]
    public void S152_R_586_a_night_shift_day_is_not_stored_before_its_window_ends()
    {
        var day = new DateOnly(2026, 12, 8);
        var night = Day(day, "22:00:00", "06:00:00", true, 1);
        Assert.False(NightlyExpectation.Stored(night, Window, new DateTime(2026, 12, 9, 7, 59, 0)));
        Assert.True(NightlyExpectation.Stored(night, Window, new DateTime(2026, 12, 9, 8, 0, 0)));
    }
}
