using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The pure rules of slice S1.38a: the validation flags and their acceptance (FR-HRM-PAY-11, BR-10), the comparison with an earlier run and its causes
/// (FR-HRM-PAY-12), when a run needs a second approver (FR-HRM-PAY-13, ruling Q2) and when two approvals come from two different people (FR-XM-32). Every
/// threshold here is a test value; the product has none.
/// </summary>
public sealed class PayRunStageUnitTests
{
    private static readonly DateOnly Start = new(2027, 3, 1);
    private static readonly DateOnly End = new(2027, 3, 31);
    private static readonly Guid Basic = Guid.CreateVersion7();
    private static readonly Guid Bonus = Guid.CreateVersion7();
    private static readonly Guid Tax = Guid.CreateVersion7();

    // ------------------------------------------------------------------ flags (PAY-11, BR-10)

    [Fact]
    public void S187_FR_HRM_PAY_11_the_acceptance_of_an_unpaid_month_falls_away_when_another_month_is_named()
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        string[] accepted = [PayFlags.LockedMonthUnpaid, PayFlags.LockedMonth(one), PayFlags.LockedMonth(two), PayFlags.AcceptedPrefix + PayFlags.LockedMonthUnpaid];
        Assert.Equal([one, two], PayFlags.LockedMonthsOf(accepted));
        Assert.Equal(accepted, PayFlags.Merge(accepted[..3], accepted));
        Assert.Equal([PayFlags.LockedMonthUnpaid], PayFlags.AcceptedOf(PayFlags.Merge([PayFlags.LockedMonthUnpaid, PayFlags.LockedMonth(two)], accepted))); // fewer months: nothing unseen
        var other = PayFlags.Merge([PayFlags.LockedMonthUnpaid, PayFlags.LockedMonth(one), PayFlags.LockedMonth(Guid.NewGuid())], accepted);
        Assert.Equal([PayFlags.LockedMonthUnpaid], PayFlags.Open(other));
        Assert.Equal(3, other.Length);
        Assert.Empty(PayFlags.Merge([], accepted));
    }

    [Fact]
    public void FR_HRM_PAY_11_FR_XM_27_G8_two_runs_pay_different_claims_only_when_everything_they_took_is_a_claim_and_none_is_in_both()
    {
        string[] claims = ["expense_claim", "benefit_claim"];
        var (a, b, c) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        static (string, Guid?)[] Of(params (string, Guid?)[] taken) => taken;
        Assert.True(PayFlags.DifferentClaims(Of(("benefit_claim", a)), Of(("benefit_claim", b), ("expense_claim", c)), claims));
        Assert.False(PayFlags.DifferentClaims(Of(("benefit_claim", a), ("benefit_claim", b)), Of(("benefit_claim", b)), claims)); // the same claim in both
        Assert.False(PayFlags.DifferentClaims(Of(("manual", null)), Of(("benefit_claim", b)), claims)); // by hand: it may be the claim once more
        Assert.False(PayFlags.DifferentClaims(Of(("benefit_claim", a)), Of(("bonus", b)), claims));
        Assert.False(PayFlags.DifferentClaims(Of(("benefit_claim", a)), [], claims)); // the other run paid it as something nobody can name
    }

    [Fact]
    public void FR_HRM_PAY_11_BR_10_negative_net_missing_bank_duplicate_and_incomplete_block_and_the_other_flags_are_warnings()
    {
        // S1.54b: the deduction limit and the minimum wage block when the company's setting says block.
        Assert.Equal([PayFlags.NegativeNet, PayFlags.Incomplete, PayFlags.MissingBank, PayFlags.Duplicate, PayFlags.DeductionAboveLimitBlocking, PayFlags.BelowMinimumWageBlocking, PayFlags.ExchangeRateChanged,
            PayFlags.MonthlyAmountUndivided], PayFlags.Blocking); // G6 (R-3283)
        Assert.Equal(
            [PayFlags.VarianceAboveThreshold, PayFlags.NoAttendance, PayFlags.MissingTaxId, PayFlags.MissingStatutoryId, PayFlags.ContributionComponentMissing, PayFlags.ContributionNotRegistered, PayFlags.RetroWaiting,
                PayFlags.DeductionAboveLimit, PayFlags.BelowMinimumWage, PayFlags.MinimumWageUnknown,
                PayFlags.EarlyOtherCurrency, PayFlags.EarlyMonthOpen, PayFlags.EarlyAfterMove, PayFlags.LockedMonthUnpaid,
                PayFlags.OvertimeNotPaid, PayFlags.LatenessNotDeducted, PayFlags.UnpaidLeaveNotDeducted, PayFlags.AbsenceNotDeducted, PayFlags.LeavePayoutNotPaid, PayFlags.TaxComponentMissing, PayFlags.TaxWordMissing, PayFlags.DaysWithoutSalary, PayFlags.DaysWithoutPayGroup, PayFlags.StructureNotForPerson, PayFlags.LeaveTakenTwice, PayFlags.InputWaiting], // G6; S1.82a (R-2171, R-2172), S1.92 (R-2353), S1.87 (R-2547), R-3612
            PayFlags.Warnings); // S1.39b: retro_waiting; S1.54b: the limits' warnings
        Assert.Equal([PayFlags.AbsentDeduction], PayFlags.Approvals); // S1.54b G1
        Assert.Empty(PayFlags.Approvals.Intersect(PayFlags.Blocking.Concat(PayFlags.Warnings)));
        Assert.Empty(PayFlags.Blocking.Intersect(PayFlags.Warnings));
        Assert.All(PayFlags.Blocking, f => Assert.True(PayFlags.IsBlocking(f)));
        Assert.All(PayFlags.Warnings, f => Assert.True(PayFlags.IsWarning(f) && !PayFlags.IsBlocking(f)));
        Assert.False(PayFlags.IsBlocking(PayFlags.Excluded));
        Assert.False(PayFlags.IsWarning(PayFlags.NotEligible));
    }

    [Fact]
    public void FR_HRM_PAY_11_an_accepted_warning_is_no_longer_open_and_a_blocking_flag_stays_open_whatever_is_stored()
    {
        string[] stored = [PayFlags.NoAttendance, PayFlags.NegativeNet, PayFlags.AcceptedPrefix + PayFlags.NoAttendance, PayFlags.AcceptedPrefix + PayFlags.NegativeNet];
        Assert.Equal([PayFlags.NegativeNet, PayFlags.NoAttendance], PayFlags.Raised(stored));
        Assert.Equal([PayFlags.NegativeNet], PayFlags.Open(stored));
        Assert.Equal([PayFlags.NoAttendance], PayFlags.AcceptedOf(stored));
    }

    [Fact]
    public void FR_HRM_PAY_11_validation_again_keeps_the_acceptance_of_a_warning_still_raised_and_drops_one_no_longer_raised()
    {
        string[] stored = [PayFlags.MissingTaxId, PayFlags.NoAttendance, PayFlags.AcceptedPrefix + PayFlags.MissingTaxId, PayFlags.AcceptedPrefix + PayFlags.NoAttendance];
        var merged = PayFlags.Merge([PayFlags.NoAttendance, PayFlags.MissingBank], stored);
        Assert.Equal([PayFlags.MissingBank, PayFlags.NoAttendance, PayFlags.AcceptedPrefix + PayFlags.NoAttendance], merged);

        // The tax identifier was added, so its acceptance falls away: if it is raised again later it must be accepted again.
        Assert.Equal([PayFlags.MissingTaxId], PayFlags.Merge([PayFlags.MissingTaxId], merged));
        Assert.Empty(PayFlags.Merge([], stored));
    }

    // ------------------------------------------------------------------ thresholds (PAY-11, PAY-12, PAY-13, ruling Q2)

    [Theory]
    [InlineData(110, 100, 10, false)] // exactly the threshold is not above it
    [InlineData(110.01, 100, 10, true)]
    [InlineData(89.99, 100, 10, true)] // a fall counts as a change
    [InlineData(90, 100, 10, false)]
    [InlineData(500, 100, 0, false)] // not set: never
    [InlineData(1, 0, 10, true)] // from nothing to something: always
    [InlineData(0, 0, 10, false)]
    [InlineData(-120, -100, 10, true)] // measured on the earlier amount's size
    public void FR_HRM_PAY_11_a_change_is_above_the_threshold_only_when_it_is_set_and_strictly_exceeded(double current, double previous, double threshold, bool above) =>
        Assert.Equal(above, PayVarianceRules.Above((decimal)current, (decimal)previous, (decimal)threshold));

    [Fact]
    public void FR_HRM_PAY_12_the_percent_of_a_change_is_of_the_earlier_amount_and_null_when_that_was_zero()
    {
        Assert.Equal(12.35m, PayVarianceRules.Percent(112.345m, 100m));
        Assert.Equal(-50m, PayVarianceRules.Percent(50m, 100m));
        Assert.Equal(0m, PayVarianceRules.Percent(0m, 0m));
        Assert.Null(PayVarianceRules.Percent(10m, 0m));
        Assert.Equal(-100m, PayVarianceRules.Percent(0m, 100m));
    }

    [Fact]
    public void FR_HRM_PAY_13_a_second_approver_is_needed_above_the_pay_group_threshold_or_above_the_variance_setting_and_never_by_default()
    {
        Assert.False(PayVarianceRules.DualRequired(1_000_000m, null, null, 0m)); // nothing set: one approver
        Assert.False(PayVarianceRules.DualRequired(1_000_000m, 1_000_000m, null, 0m)); // at the threshold: not above
        Assert.True(PayVarianceRules.DualRequired(1_000_000.01m, 1_000_000m, null, 0m));
        Assert.False(PayVarianceRules.DualRequired(120m, null, 100m, 20m));
        Assert.True(PayVarianceRules.DualRequired(120.01m, null, 100m, 20m));
        Assert.False(PayVarianceRules.DualRequired(500m, null, 100m, 0m)); // variance setting not set
        Assert.False(PayVarianceRules.DualRequired(500m, null, null, 20m)); // no comparison run: no variance
    }

    [Theory]
    [InlineData(1, null, 0, "total_net")]
    [InlineData(0, null, 0, "total_net")]
    [InlineData(1, 40, 0, "total_net,variance_percent")]
    [InlineData(1, 1, 1, "total_net,previous_total_net,already_paid,variance_percent")]
    [InlineData(2, 1, 0, "previous_total_net,variance_percent")]
    [InlineData(40, 41, 1, "already_paid,variance_percent")]
    [InlineData(40, null, 1, "already_paid")]
    [InlineData(2, 2, 2, "")]
    [InlineData(2, null, 0, "")]
    public void FR_HRM_PAY_13_FR_HRM_MSEC_09_R2690_a_total_behind_which_fewer_than_two_people_stand_is_left_out(int paid, int? previouslyPaid, int paidEarly, string left) =>
        Assert.Equal(left, string.Join(',', PayVarianceRules.LeftOut(paid, previouslyPaid, paidEarly)));

    // ------------------------------------------------------------------ two people (PAY-13, FR-XM-32)

    [Fact]
    public void FR_XM_32_FR_HRM_PAY_13_two_approvals_count_only_when_two_different_people_gave_them()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var c = Guid.CreateVersion7();
        Assert.False(PayApprovalRules.TwoDistinct([]));
        Assert.False(PayApprovalRules.TwoDistinct([(a, null)]));
        Assert.False(PayApprovalRules.TwoDistinct([(a, null), (a, null)])); // one person, two steps
        Assert.False(PayApprovalRules.TwoDistinct([(a, null), (b, a)])); // a delegate approving for the first approver
        Assert.False(PayApprovalRules.TwoDistinct([(b, a), (a, null)]));
        Assert.False(PayApprovalRules.TwoDistinct([(b, a), (c, b)])); // the delegate of the first step approves again for someone else
        Assert.True(PayApprovalRules.TwoDistinct([(a, null), (b, null)]));
        Assert.True(PayApprovalRules.TwoDistinct([(a, null), (a, null), (b, c)]));
    }

    // ------------------------------------------------------------------ causes (PAY-12)

    [Fact]
    public void FR_HRM_PAY_12_a_joiner_has_no_earlier_result_or_joined_in_the_period_and_a_leaver_separates_by_its_end()
    {
        Assert.Equal([VarianceCauses.Joiner], PayVarianceRules.Causes(null, Snapshot(), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Joiner], PayVarianceRules.Causes(Snapshot(), Snapshot(joined: Start.AddDays(9)), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Leaver], PayVarianceRules.Causes(Snapshot(), Snapshot(left: End.AddDays(-5)), statutoryChanged: false));
        Assert.Empty(PayVarianceRules.Causes(Snapshot(), Snapshot(left: End.AddDays(1)), statutoryChanged: false));
        Assert.Equal([VarianceCauses.NotInRun], PayVarianceRules.Causes(Snapshot(), null, statutoryChanged: false));
        Assert.Empty(PayVarianceRules.Causes(null, null, statutoryChanged: false));
    }

    [Fact]
    public void FR_HRM_PAY_12_a_revision_an_input_attendance_and_tax_are_told_apart_from_the_two_snapshots()
    {
        var before = Snapshot();
        Assert.Empty(PayVarianceRules.Causes(before, Snapshot(), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Revision], PayVarianceRules.Causes(before, Snapshot(basic: 55_000m, revisedFrom: Start.AddDays(14)), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Inputs], PayVarianceRules.Causes(before, Snapshot(bonus: 5_000m), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Attendance], PayVarianceRules.Causes(before, Snapshot(absent: 2), statutoryChanged: false));
        Assert.Equal([VarianceCauses.Tax], PayVarianceRules.Causes(before, Snapshot(), statutoryChanged: true));
        Assert.Equal([VarianceCauses.Revision, VarianceCauses.Inputs, VarianceCauses.Attendance], PayVarianceRules.Causes(before, Snapshot(basic: 55_000m, bonus: 1m, absent: 1), statutoryChanged: false));
    }

    [Fact]
    public void FR_HRM_PAY_12_each_component_gets_the_cause_that_explains_it()
    {
        var before = Snapshot(bonus: 1_000m);
        var after = Snapshot(basic: 55_000m, bonus: 5_000m, absent: 1);
        var causes = PayVarianceRules.Causes(before, after, statutoryChanged: false);
        Assert.Equal(VarianceCauses.Inputs, PayVarianceRules.ComponentCause(Bonus, statutory: false, before, after, causes));
        Assert.Equal(VarianceCauses.Revision, PayVarianceRules.ComponentCause(Basic, statutory: false, before, after, causes));
        Assert.Equal(VarianceCauses.Tax, PayVarianceRules.ComponentCause(Tax, statutory: true, before, after, causes));

        // A component nothing named changed only with the attendance (for example pro-rated by absent days), or for a joiner.
        Assert.Equal(VarianceCauses.Attendance, PayVarianceRules.ComponentCause(Guid.CreateVersion7(), statutory: false, before, after, causes));
        Assert.Equal(VarianceCauses.Joiner, PayVarianceRules.ComponentCause(Basic, statutory: false, null, after, [VarianceCauses.Joiner]));
        Assert.Null(PayVarianceRules.ComponentCause(Guid.CreateVersion7(), statutory: false, before, before, []));
    }

    [Fact]
    public void FR_HRM_PAY_11_an_employee_without_attendance_data_has_no_processed_day_in_the_snapshot()
    {
        Assert.False(PayVarianceRules.NoAttendance(Snapshot()));
        Assert.False(PayVarianceRules.NoAttendance(Snapshot(worked: 0, absent: 3))); // absent days are processed days
        Assert.True(PayVarianceRules.NoAttendance(Snapshot(worked: 0)));
        Assert.True(PayVarianceRules.NoAttendance(Snapshot(worked: 0, bonus: 100m))); // other inputs are not attendance
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A snapshot of one employee in March 2027: a basic salary row (revised from a date when asked), worked and absent days, a one-time bonus.</summary>
    private static PaySnapshot Snapshot(DateOnly? joined = null, DateOnly? left = null, decimal basic = 50_000m, DateOnly? revisedFrom = null, decimal bonus = 0m, int worked = 20, int absent = 0)
    {
        var employment = Guid.Parse("01950000-0000-7000-8000-000000000001");
        var compensation = new List<SnapshotCompensation> { new(Guid.Empty, Guid.Empty, Start.AddYears(-1), revisedFrom, "PKR", [new SnapshotCompensationLine(Basic, 50_000m, null, null)]) };
        if (revisedFrom is { } from)
        {
            compensation.Add(new SnapshotCompensation(Guid.Empty, Guid.Empty, from, null, "PKR", [new SnapshotCompensationLine(Basic, basic, null, null)]));
        }
        else if (basic != 50_000m)
        {
            compensation[0] = compensation[0] with { Lines = [new SnapshotCompensationLine(Basic, basic, null, null)] };
        }

        var inputs = new List<PayInputItem>();
        for (var i = 0; i < worked; i++)
        {
            inputs.Add(new PayInputItem(employment, PayVarianceRules.AttendanceProvider, PayVarianceRules.AttendanceDays, null, PayInputNames.WorkedDays, 1m, Start.AddDays(i)));
        }

        for (var i = 0; i < absent; i++)
        {
            inputs.Add(new PayInputItem(employment, PayVarianceRules.AttendanceProvider, PayVarianceRules.AttendanceDays, null, PayInputNames.AbsentDays, 1m, Start.AddDays(25 + i)));
        }

        if (bonus != 0m)
        {
            inputs.Add(new PayInputItem(employment, "pay_inputs", "hrm.pay_inputs", Guid.CreateVersion7(), ComponentId: Bonus, Amount: bonus));
        }

        return new PaySnapshot(
            PayEngine.Version,
            new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.Empty, Guid.Empty, Guid.CreateVersion7(), 2026, 9, Start, End, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(employment, "permanent", joined ?? Start.AddYears(-2), left, [new DateRange(joined ?? Start, left is { } l && l < End ? l : End)]),
            [],
            new SnapshotDays(false, []),
            compensation,
            [],
            [],
            [],
            inputs,
            [],
            new Dictionary<string, JsonElement>());
    }
}
