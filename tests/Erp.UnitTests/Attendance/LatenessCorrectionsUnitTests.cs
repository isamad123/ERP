using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>What corrections of closed days leave of the lateness deductions of a calendar month (G7, B25, R-3760, R-3761; FR-HRM-ATT-13). TEST ONLY rule: two late days a month free, one early leaving free.</summary>
public sealed class LatenessCorrectionsUnitTests
{
    private static readonly PenaltyRule Late = new(2, PenaltyRule.PayDeduction, null, null);
    private static readonly PenaltyRule Early = new(1, PenaltyRule.PayDeduction, null, null);

    private static DateOnly D(int day, int month = 5) => new(2031, month, day);

    private static PenaltyDay LateDay(DateOnly date, int late = 20, int early = 0) => new(date, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "late", late, early, Late, Early);

    private static AdjustedDaySummary Day(string? result, int late = 0, int early = 0, bool lateWaived = false, bool earlyWaived = false) => new(result, 480, late, early, 0, 0m, 0m, lateWaived, earlyWaived);

    /// <summary>The deductions the engine made for the recorded days, and what is left of each after the corrections: day to minutes.</summary>
    private static Dictionary<(DateOnly, string), int> LeftOf(IReadOnlyList<PenaltyDay> days, Dictionary<DateOnly, AdjustedDaySummary> corrected)
    {
        var penalties = days.GroupBy(d => LatenessAndOvertime.Month(d.Date).First).SelectMany(LatenessAndOvertime.Plan).Select(p => new AppliedPenalty(Guid.NewGuid(), p.Day.Date, p.Kind, p.Minutes)).ToList();
        var left = LatenessCorrections.Left(days, corrected, penalties);
        return penalties.ToDictionary(p => (p.Date, p.Kind), p => left.GetValueOrDefault(p.Id, p.Minutes));
    }

    [Fact]
    public void G7_FR_HRM_ATT_13_one_late_day_less_takes_the_last_deduction_of_the_month_away_and_no_other_month_is_touched()
    {
        PenaltyDay[] days = [LateDay(D(5)), LateDay(D(6)), LateDay(D(7)), LateDay(D(8)), LateDay(D(2, 6)), LateDay(D(3, 6)), LateDay(D(4, 6))];
        // Four late days in May: the third and fourth are deducted. The first was not late: the second and third are free now, the fourth stays.
        var left = LeftOf(days, new() { [D(5)] = Day("present") });
        Assert.Equal((0, 20, 20), (left[(D(7), "late")], left[(D(8), "late")], left[(D(4, 6), "late")]));
        // The deducted day itself was not late.
        Assert.Equal((20, 0), (LeftOf(days, new() { [D(8)] = Day("present") })[(D(7), "late")], LeftOf(days, new() { [D(8)] = Day("present") })[(D(8), "late")]));
        Assert.All(LeftOf(days, []).Values, m => Assert.Equal(20, m));
    }

    [Theory]
    [InlineData(5, 5)] // fewer minutes: the deduction goes down
    [InlineData(90, 20)] // more minutes: never up
    [InlineData(0, 0)] // none: gone, whatever the result still says
    public void G7_FR_HRM_ATT_13_the_minutes_of_a_deduction_that_stays_only_ever_go_down(int corrected, int left)
    {
        PenaltyDay[] days = [LateDay(D(5)), LateDay(D(6)), LateDay(D(7))];
        Assert.Equal(left, LeftOf(days, new() { [D(7)] = Day("late", corrected) })[(D(7), "late")]);
    }

    [Fact]
    public void G7_FR_HRM_ATT_13_a_correction_never_adds_a_deduction_not_in_closed_days_and_not_in_open_ones()
    {
        PenaltyDay[] days = [LateDay(D(5)), LateDay(D(6)), LateDay(D(8))];
        var corrected = new Dictionary<DateOnly, AdjustedDaySummary> { [D(7)] = Day("late", 45) }; // a day that had no result at all turns out late: the fourth late day of the month
        Assert.Equal(20, LeftOf(days, corrected)[(D(8), "late")]);
        Assert.Equal([D(8)], LatenessCorrections.Due(days, corrected).Select(p => p.Day.Date)); // what the engine keeps in open days: nothing new
        Assert.Empty(LatenessCorrections.Due([LateDay(D(5)), LateDay(D(8))], corrected)); // two late days recorded, both free: the third, corrected, makes neither due
        Assert.Empty(LatenessCorrections.Due(days, new Dictionary<DateOnly, AdjustedDaySummary> { [D(5)] = Day("on_leave") }));
    }

    [Fact]
    public void G7_R_3761_a_waived_deduction_is_gone_and_its_day_still_counts_and_each_kind_is_waived_for_itself()
    {
        PenaltyDay[] days = [LateDay(D(5)), LateDay(D(6), early: 15), LateDay(D(7), early: 25), LateDay(D(8))];
        var left = LeftOf(days, new() { [D(7)] = Day("late", 20, 25, lateWaived: true) });
        Assert.Equal((0, 25, 20), (left[(D(7), "late")], left[(D(7), "early")], left[(D(8), "late")]));
        left = LeftOf(days, new() { [D(7)] = Day("late", 20, 25, earlyWaived: true) });
        Assert.Equal((20, 0), (left[(D(7), "late")], left[(D(7), "early")]));
    }

    [Fact]
    public void G7_R_3761_the_summary_says_a_waiver_only_where_there_is_one_and_reads_the_ones_written_before()
    {
        var plain = AttendanceLockRules.ToJson([(D(5), Day("late", 20))]);
        Assert.DoesNotContain("Waived", plain.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase); // what was stored before reads and writes the same
        Assert.Equal(Day("late", 20), AttendanceLockRules.FromJson(plain)[0].Day);
        var waived = Day("late", 20, 5, lateWaived: true, earlyWaived: true);
        Assert.Equal(waived, AttendanceLockRules.FromJson(AttendanceLockRules.ToJson([(D(5), waived)]))[0].Day);
        // A later correction of the day keeps the waiver.
        Assert.True(AttendanceLockRules.Corrected("attendance", waived, new AdjustedDayInput { Date = D(5), Result = "present" }).LateWaived);
        Assert.Contains("kind", AttendanceLockRules.CheckAdjustment(new AttendanceAdjustmentRequestInput { Kind = AttendanceLockRules.PenaltyWaiver, Reason = "x", Days = [new AdjustedDayInput { Date = D(5) }] }).Keys);
    }
}
