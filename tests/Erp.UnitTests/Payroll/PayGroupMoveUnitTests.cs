using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>From which day another pay group can pay somebody (slice S1.87b, R-2632; FR-HRM-PAY-01).</summary>
public sealed class PayGroupMoveUnitTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid Person = Guid.NewGuid();

    private static DateOnly D(int month, int day) => new(2031, month, day);

    private static PayGroupSpan From(int month, int day, Guid? group, DateOnly? to = null) => new(D(month, day), to, group);

    private static PaidDays Paid(int month, Guid group, int first = 1) => new(Person, D(month, first), D(month, 1).AddMonths(1).AddDays(-1), group);

    [Fact]
    public void FR_HRM_PAY_01_R_2632_the_first_possible_day_is_the_one_after_the_last_day_the_other_group_paid()
    {
        PayGroupSpan[] stored = [From(1, 1, A)];
        Assert.Equal(D(3, 1), PayGroupMoveRules.FirstPossible(stored, [From(1, 1, A, D(1, 15)), From(1, 15, B)], [Paid(1, A), Paid(2, A)]));
        Assert.Equal(D(2, 1), PayGroupMoveRules.FirstPossible(stored, [From(1, 1, A, D(1, 31)), From(1, 31, B)], [Paid(1, A)])); // its last day too
        Assert.Null(PayGroupMoveRules.FirstPossible(stored, [From(1, 1, A, D(2, 1)), From(2, 1, B)], [Paid(1, A)]));
        Assert.Null(PayGroupMoveRules.FirstPossible(stored, [From(1, 1, A, D(2, 1)), From(2, 1, B)], []));
    }

    [Fact]
    public void FR_HRM_PAY_01_R_2632_only_days_on_which_the_pay_group_becomes_another_one_count()
    {
        // Already in the group on the paid days (recorded before the rule): a change of something else, or a move from a later day, is not stopped.
        PayGroupSpan[] stored = [From(1, 1, B)];
        Assert.Null(PayGroupMoveRules.FirstPossible(stored, [From(1, 1, B, D(1, 10)), From(1, 10, B)], [Paid(1, A)]));

        // A later event keeps the other group: its paid days are not the change's.
        Assert.Null(PayGroupMoveRules.FirstPossible([From(1, 1, null, D(2, 1)), From(2, 1, A)], [From(1, 1, B, D(2, 1)), From(2, 1, A)], [Paid(2, A)]));

        // Partly in the group already: only the other days count.
        Assert.Null(PayGroupMoveRules.FirstPossible([From(1, 1, A, D(1, 15)), From(1, 15, B)], [From(1, 1, A, D(1, 15)), From(1, 15, B)], [Paid(1, A, first: 15)]));
        Assert.Equal(D(2, 1), PayGroupMoveRules.FirstPossible([From(1, 1, A, D(1, 15)), From(1, 15, B)], [From(1, 1, B)], [Paid(1, A)]));

        // To no pay group: no run pays it, so nothing can fail.
        Assert.Null(PayGroupMoveRules.FirstPossible([From(1, 1, A)], [From(1, 1, null)], [Paid(1, A)]));

        // From none into a group while another one paid the days (put back to none meanwhile).
        Assert.Equal(D(2, 1), PayGroupMoveRules.FirstPossible([From(1, 1, null)], [From(1, 1, B)], [Paid(1, A)]));
        Assert.Null(PayGroupMoveRules.FirstPossible([From(1, 1, null)], [From(1, 1, B)], [Paid(1, B)]));
    }
}
