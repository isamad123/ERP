using Erp.Hrm.Application.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>The pure rules of the person's own month and day reads (slice S1.68a, R-1011; review S1.68 L6): the month asked for and the flags of a day.</summary>
public sealed class MyAttendanceUnitTests
{
    private static readonly DateOnly Today = new(2026, 12, 14);

    [Fact]
    public void FR_HRM_MOB_41_the_month_is_the_company_month_when_absent_and_reads_yyyy_mm()
    {
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), MyAttendanceRules.Month(null, Today));
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), MyAttendanceRules.Month("  ", Today));
        Assert.Equal((new DateOnly(2024, 2, 1), new DateOnly(2024, 2, 29)), MyAttendanceRules.Month("2024-02", Today)); // a leap February ends on the 29th
        Assert.Equal((new DateOnly(2025, 11, 1), new DateOnly(2025, 11, 30)), MyAttendanceRules.Month(" 2025-11 ", Today));
        foreach (var unreadable in new[] { "2026-13", "2026-1", "26-12", "2026/12", "2026-12-01", "december" })
        {
            Assert.Null(MyAttendanceRules.Month(unreadable, Today));
        }
    }

    [Fact]
    public void FR_HRM_MOB_41_a_month_after_the_company_month_has_not_started()
    {
        Assert.False(MyAttendanceRules.IsFuture(new DateOnly(2026, 12, 1), Today));
        Assert.False(MyAttendanceRules.IsFuture(new DateOnly(2026, 1, 1), Today));
        Assert.True(MyAttendanceRules.IsFuture(new DateOnly(2027, 1, 1), Today));
        Assert.True(MyAttendanceRules.IsFuture(new DateOnly(2027, 1, 1), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void FR_HRM_MOB_42_a_day_carries_its_flags_in_a_fixed_order()
    {
        Assert.Empty(MyAttendanceRules.Flags(false, false, false));
        Assert.Equal(["exception_open", "request_pending", "locked"], MyAttendanceRules.Flags(true, true, true));
        Assert.Equal(["locked"], MyAttendanceRules.Flags(false, false, true));
        Assert.Equal(["request_pending"], MyAttendanceRules.Flags(false, true, false));
    }
}
