using Erp.Kernel.Domain.ControlPlane;

namespace Erp.UnitTests.ControlPlane;

/// <summary>When the data of a customer who leaves may be deleted (slice G19, R-3372 to R-3378; FR-ADM-PLT-11, FR-KRN-TEN-10): every condition by itself, the waiting time, and what a missing setting means.</summary>
public sealed class OffboardingRulesTests
{
    private static readonly DateTimeOffset Closed = new(2031, 7, 1, 23, 30, 0, TimeSpan.Zero);

    private static readonly OffboardingFacts Settled = new(false, true, OffboardingStatuses.Closed, Closed, null, 90, false, CopyStatements.Received, 0, false);

    private static DateTimeOffset At(int days) => Closed.AddDays(days);

    [Theory]
    [InlineData(0, 31)]      // the legal period is shorter than the floor: 30 full days after the closing
    [InlineData(30, 31)]
    [InlineData(31, 32)]
    [InlineData(3650, 3651)]
    public void G19_R_3373_nothing_is_deleted_before_the_floor_and_the_legal_period_are_over_in_full_days(int legal, int after) =>
        Assert.Equal(new DateOnly(2031, 7, 1).AddDays(after), OffboardingRules.FirstDay(Closed, legal, null));

    [Fact]
    public void G19_R_3373_a_later_agreed_day_counts_and_an_earlier_one_does_not()
    {
        Assert.Equal(new DateOnly(2032, 1, 1), OffboardingRules.FirstDay(Closed, 90, new DateOnly(2032, 1, 1)));
        Assert.Equal(new DateOnly(2031, 9, 30), OffboardingRules.FirstDay(Closed, 90, new DateOnly(2031, 8, 1)));
        Assert.Null(OffboardingRules.FirstDay(Closed, null, new DateOnly(2031, 8, 1)));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("3650", 3650)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" 30", null)]
    [InlineData("-1", null)]
    [InlineData("30.5", null)]
    [InlineData("thirty", null)]
    [InlineData("99999999", null)]
    public void G19_R_3373_a_legal_period_that_is_not_a_whole_number_of_days_counts_as_not_set(string? setting, int? expected) => Assert.Equal(expected, OffboardingRules.KeepDays(setting));

    [Fact]
    public void G19_R_3373_R_3374_R_3375_each_condition_stands_in_the_way_by_itself()
    {
        Assert.Empty(OffboardingRules.Unmet(Settled, At(91)));
        (OffboardingFacts Facts, int Day, string Error)[] cases =
        [
            (Settled with { OnPremises = true }, 91, OffboardingErrors.AtTheCustomers),
            (Settled with { HasDatabase = false }, 91, OffboardingErrors.NoDatabase),
            (Settled with { Status = null, ClosedAt = null }, 91, OffboardingErrors.NotClosed),
            (Settled with { Status = OffboardingStatuses.Cancelled }, 91, OffboardingErrors.NotClosed),
            (Settled with { Status = OffboardingStatuses.Deleting }, 91, OffboardingErrors.Begun),
            (Settled with { Status = OffboardingStatuses.Deleted }, 91, OffboardingErrors.Begun),
            (Settled with { LegalHold = true }, 91, OffboardingErrors.LegalHold),
            (Settled with { LegalKeepDays = null }, 91, OffboardingErrors.KeepNotSet),
            (Settled, 90, OffboardingErrors.TooEarly),
            (Settled with { AgreedUntil = new DateOnly(2032, 1, 1) }, 91, OffboardingErrors.TooEarly),
            (Settled with { CopyState = null }, 91, OffboardingErrors.CopyMissing),
            (Settled with { CopyState = "promised" }, 91, OffboardingErrors.CopyMissing),
            (Settled with { FilesHeld = null }, 91, OffboardingErrors.HoldsNotCounted),
            (Settled with { Busy = true }, 91, OffboardingErrors.Busy),
        ];
        Assert.All(cases, c => Assert.Equal([c.Error], OffboardingRules.Unmet(c.Facts, At(c.Day))));
    }

    [Fact]
    public void G19_R_3378_a_repeated_deletion_waits_for_no_time_and_no_copy_but_a_legal_hold_still_stops_it()
    {
        var again = Settled with { Repeats = true, LegalKeepDays = null, CopyState = null, FilesHeld = null };
        Assert.Empty(OffboardingRules.Unmet(again, At(0)));
        Assert.Equal([OffboardingErrors.LegalHold, OffboardingErrors.Busy], OffboardingRules.Unmet(again with { LegalHold = true, Busy = true }, At(0)));
    }
}
