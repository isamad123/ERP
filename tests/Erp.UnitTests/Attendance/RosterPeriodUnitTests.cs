#pragma warning disable CA1861 // literal test data arrays, each used once
using Erp.Hrm.Application.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>The dates of a copied roster and what the checks say about other rosters and locked days (G25; FR-HRM-ATT-07, FR-XM-26; R-3782, R-3784).</summary>
public sealed class RosterPeriodUnitTests
{
    private static DateOnly D(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2031-01-01", "2031-01-31", null, "2031-02-01", "2031-02-28")]
    [InlineData("2031-04-01", "2031-04-30", null, "2031-05-01", "2031-05-31")]
    [InlineData("2032-01-01", "2032-01-31", null, "2032-02-01", "2032-02-29")]
    [InlineData("2031-01-01", "2031-02-28", null, "2031-03-01", "2031-04-30")]
    [InlineData("2031-12-01", "2031-12-31", null, "2032-01-01", "2032-01-31")]
    [InlineData("2031-01-01", "2031-01-31", "2031-06-01", "2031-06-01", "2031-06-30")]
    [InlineData("2031-01-01", "2031-01-31", "2031-02-10", "2031-02-10", "2031-03-12")]
    [InlineData("2031-03-03", "2031-03-09", null, "2031-03-10", "2031-03-16")]
    [InlineData("2031-03-01", "2031-03-30", null, "2031-03-31", "2031-04-29")]
    public void G25_FR_HRM_ATT_07_a_roster_of_whole_months_is_copied_to_whole_months_and_any_other_keeps_its_number_of_days(string start, string end, string? from, string first, string last) =>
        Assert.Equal((D(first), D(last)), RosterPeriods.Next(D(start), D(end), from is null ? null : D(from)));

    [Fact]
    public void G25_FR_HRM_ATT_07_a_day_the_longer_month_has_more_repeats_the_same_weekday_a_week_before()
    {
        Assert.Equal(29, RosterPeriods.SourceDay(29, 30));
        Assert.Equal(23, RosterPeriods.SourceDay(30, 30));
        Assert.Equal([27, 21, 22, 23], Enumerable.Range(27, 4).Select(i => RosterPeriods.SourceDay(i, 28)));
        Assert.Equal(0, RosterPeriods.SourceDay(14, 7));
        Assert.Equal(6, RosterPeriods.SourceDay(20, 7));
        Assert.Equal([0, 1, 2, 0, 1], Enumerable.Range(0, 5).Select(i => RosterPeriods.SourceDay(i, 3)));
        for (var days = 1; days <= 31; days++)
        {
            for (var i = 0; i < 100; i++)
            {
                Assert.InRange(RosterPeriods.SourceDay(i, days), 0, days - 1);
            }
        }
    }

    [Fact]
    public void G25_FR_HRM_ATT_10_days_worked_out_again_are_joined_only_where_they_follow_each_other()
    {
        var days = new[] { "2031-03-05", "2031-03-03", "2031-03-04", "2031-03-04", "2031-03-10" }.Select(D);
        Assert.Equal([(D("2031-03-03"), D("2031-03-05")), (D("2031-03-10"), D("2031-03-10"))], RosterPeriods.Stretches(days, 62));
        var long1 = RosterPeriods.Stretches(Enumerable.Range(0, 100).Select(D("2031-01-01").AddDays), 62);
        Assert.Equal([(D("2031-01-01"), D("2031-03-03")), (D("2031-03-04"), D("2031-04-10"))], long1);
        Assert.Empty(RosterPeriods.Stretches([], 62));
    }

    [Fact]
    public void G25_FR_HRM_ATT_07_FR_XM_26_a_day_off_that_another_published_roster_has_and_a_locked_day_stop_publishing()
    {
        var (person, other) = (Guid.NewGuid(), Guid.NewGuid());
        var days = new[] { new RosterDay(person, D("2031-03-03"), "weekly_off", null, null), new RosterDay(person, D("2031-03-04"), "weekly_off", null, null) };
        IReadOnlyList<RosterCheckMessage> Run(bool published, params string[] locked) => RosterChecks.Run(
            D("2031-03-03"), D("2031-03-04"), days, [new OtherRosterDay(other, person, D("2031-03-03"), "weekly_off", null, published)], new Dictionary<Guid, ShiftTimes>(), (_, _) => null,
            new Dictionary<Guid, EmploymentSpan>(), (_, _) => false, (_, d) => locked.Contains(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Empty(Run(published: false)); // two drafts with a day off hinder nobody
        var clash = Assert.Single(Run(published: true));
        Assert.Equal((RosterChecks.DoubleAssignment, RosterChecks.Error, (object?)other), (clash.Code, clash.Severity, clash.Detail!["otherRosterId"]));
        var closed = Assert.Single(Run(false, "2031-03-04"));
        Assert.Equal((RosterChecks.PeriodLocked, RosterChecks.Error, D("2031-03-04")), (closed.Code, closed.Severity, closed.Date));
    }
}
