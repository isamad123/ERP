using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>The pure rules of the PIN at the shared check-in screen (slice G21, R-3405, R-3407; FR-HRM-ATT-01).</summary>
[Trait("Requirement", "FR-HRM-ATT-01")]
public sealed class KioskPinUnitTests
{
    private static readonly DateTimeOffset T0 = new(2027, 1, 4, 6, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, KioskPinRules.Invalid)]
    [InlineData("", KioskPinRules.Invalid)]
    [InlineData("73 154", KioskPinRules.Invalid)]
    [InlineData("-73154", KioskPinRules.Invalid)]
    [InlineData("٧٣٩١٥٤", KioskPinRules.Invalid)]
    [InlineData("7391548260513", KioskPinRules.Invalid)]
    [InlineData("73915", KioskPinRules.TooShort)]
    [InlineData("000000", KioskPinRules.Easy)]
    [InlineData("123456", KioskPinRules.Easy)]
    [InlineData("890123", KioskPinRules.Easy)]
    [InlineData("210987", KioskPinRules.Easy)]
    [InlineData("474747", KioskPinRules.Easy)]
    [InlineData("4747474", KioskPinRules.Easy)]
    [InlineData("739739", KioskPinRules.Easy)]
    [InlineData("004711", KioskPinRules.Easy)]
    [InlineData("0000812345", KioskPinRules.Easy)]
    [InlineData("112233", KioskPinRules.Easy)]
    [InlineData("111222", KioskPinRules.Easy)]
    [InlineData("123321", KioskPinRules.Easy)]
    [InlineData("4837384", KioskPinRules.Easy)]
    [InlineData("147258", KioskPinRules.Easy)]
    [InlineData("159753", KioskPinRules.Easy)]
    [InlineData("123654", KioskPinRules.Easy)]
    [InlineData("2580147", KioskPinRules.Easy)]
    [InlineData("100000", KioskPinRules.Easy)]
    [InlineData("135791", KioskPinRules.Easy)]
    [InlineData("739154", null)]
    [InlineData("471100", null)]
    [InlineData("147259", null)]
    [InlineData("199073", null)]
    [InlineData("112234", null)]
    [InlineData("100002", null)]
    [InlineData("739154826051", null)]
    public void FR_HRM_ATT_01_G21_which_PINs_are_refused(string? pin, string? problem) =>
        Assert.Equal(problem, KioskPinRules.Problem(pin, 6, ["K-4711", "812345", "GATE"]));

    [Theory]
    [InlineData("1122")]
    [InlineData("2580")]
    [InlineData("0852")]
    [InlineData("1357")]
    [InlineData("1221")]
    [InlineData("5000")]
    [InlineData("1900")]
    [InlineData("1990")]
    [InlineData("2027")]
    [InlineData("2099")]
    public void FR_HRM_ATT_01_G21_four_digits_that_people_choose_first_are_refused(string pin) => Assert.Equal(KioskPinRules.Easy, KioskPinRules.Problem(pin, 4, []));

    [Fact]
    public void FR_HRM_ATT_01_G21_most_PINs_of_four_and_six_digits_are_free()
    {
        // The rules take the first guesses away, not the choice: how many of all PINs stay.
        Assert.InRange(Enumerable.Range(0, 10_000).Count(n => KioskPinRules.Problem(n.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), 4, []) is null), 9_300, 10_000);
        Assert.InRange(Enumerable.Range(0, 1_000_000).Count(n => !KioskPinRules.IsEasy(n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))), 990_000, 1_000_000);
    }

    [Fact]
    public void FR_HRM_ATT_01_G21_the_shortest_length_never_falls_below_four()
    {
        Assert.Equal(KioskPinRules.TooShort, KioskPinRules.Problem("739", 0, []));
        Assert.Null(KioskPinRules.Problem("7391", 0, []));
        Assert.Null(KioskPinRules.Problem("739154826051", 99, []));
    }

    [Fact]
    public void FR_HRM_ATT_01_G21_the_changeover_counts_from_the_last_time_it_was_switched_on()
    {
        Assert.Null(KioskPinRules.OnSince(false, []));
        Assert.Equal(DateTimeOffset.MinValue, KioskPinRules.OnSince(true, []));
        Assert.Equal(T0, KioskPinRules.OnSince(false, [(T0, true), (T0.AddDays(1), true)])); // another value that leaves it on begins nothing
        Assert.Equal(DateTimeOffset.MinValue, KioskPinRules.OnSince(true, [(T0, true)]));
        Assert.Equal(T0.AddDays(2), KioskPinRules.OnSince(true, [(T0, false), (T0.AddDays(2), true)]));
        Assert.Null(KioskPinRules.OnSince(true, [(T0, false)]));
        Assert.Equal(new DateOnly(2027, 1, 18), KioskPinRules.RequiredFrom(new DateOnly(2027, 1, 4), 14));
        Assert.Equal(new DateOnly(2027, 1, 4), KioskPinRules.RequiredFrom(new DateOnly(2027, 1, 4), 0));
    }

    [Fact]
    public void FR_HRM_ATT_01_G21_what_HR_reads_of_a_person()
    {
        Assert.Equal(KioskPinStates.Set, KioskPinRules.StateOf(true, null, T0));
        Assert.Equal(KioskPinStates.Waiting, KioskPinRules.StateOf(false, T0.AddMinutes(1), T0));
        Assert.Equal(KioskPinStates.None, KioskPinRules.StateOf(false, T0, T0));
        Assert.Equal(KioskPinStates.None, KioskPinRules.StateOf(false, null, T0));
    }
}
