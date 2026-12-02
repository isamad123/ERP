using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Slice S1.54 part b (CR-126 S1.54b detail): the pure rules of the configurable gaps G1 (absent days unpaid), G4 (yearly overtime cap), G5 (weekly compliance recurrence),
/// G8 (deduction limit) and G9 (minimum-wage check), and the approval class of the payroll flags. Every number is the test's own (TEST values, never a statutory figure).
/// </summary>
public sealed class ConfigurableGapsUnitTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ------------------------------------------------------------------ G1 absent days unpaid (FR-HRM-PAY-07, FR-HRM-ATT-09)

    [Fact]
    public void FR_HRM_ATT_09_G1_absent_days_are_not_unpaid_unless_the_policy_turns_it_on_with_a_start_date_a_divisor_and_a_kind()
    {
        Assert.Null(AbsentDayRule.Read(J("""{"lateGraceMinutes":5}""")));
        var off = AbsentDayRule.Read(J("""{"absentDays":{"unpaid":false}}"""))!;
        Assert.False(off.Active);
        Assert.False(off.Counts(new DateOnly(2027, 3, 3), "absent", anyPunch: false, leaveOrDuty: false));
        Assert.Empty(AttendancePolicy.Check(J("""{"absentDays":{"unpaid":false}}""")));

        var errors = AttendancePolicy.Check(J("""{"absentDays":{"unpaid":true}}"""));
        Assert.Equal([AttendancePolicy.AbsentFromRequired], errors["absentDays.from"]);
        Assert.Equal([AttendancePolicy.AbsentDivisorRequired], errors["absentDays.divisor"]);
        Assert.Equal([AttendancePolicy.AbsentKindsRequired], errors["absentDays.kinds"]);
        Assert.Equal([AttendancePolicy.AbsentFromRequired], AttendancePolicy.Check(J("""{"absentDays":{"unpaid":true,"from":"2027-02-30","divisor":30,"kinds":["no_punch"]}}"""))["absentDays.from"]);
        Assert.Equal([AbsentDayRule.NoPunch], AbsentDayRule.KindsAllowed);

        // TEST divisor 26: any value the customer types; the product has none.
        var rule = AbsentDayRule.Read(J("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":26,"kinds":["no_punch"]}}"""))!;
        Assert.True(rule.Active);
        Assert.Equal(26m, rule.Divisor);
        Assert.False(rule.Counts(new DateOnly(2027, 3, 1), "absent", false, false));   // before the start date
        Assert.True(rule.Counts(new DateOnly(2027, 3, 2), "absent", false, false));
        Assert.False(rule.Counts(new DateOnly(2027, 3, 3), "absent", true, false));    // a punch: absent for working too little, not a no-punch day
        Assert.False(rule.Counts(new DateOnly(2027, 3, 3), "absent", false, true));    // approved leave or duty on the day
        Assert.False(rule.Counts(new DateOnly(2027, 3, 3), "half_day", false, false));
        Assert.False(rule.Counts(new DateOnly(2027, 3, 3), "incomplete", false, false));
    }

    [Fact]
    public void FR_HRM_ATT_09_G1_review_2_two_rules_have_the_same_effect_only_when_both_are_off_or_both_count_the_same_days_at_the_same_divisor()
    {
        AbsentDayRule? R(string json) => AbsentDayRule.Read(J(json));
        Assert.True(AbsentDayRule.SameEffect(null, R("""{"absentDays":{"unpaid":false}}""")));
        Assert.True(AbsentDayRule.SameEffect(R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}"""), R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}""")));
        Assert.False(AbsentDayRule.SameEffect(R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}"""), R("""{"absentDays":{"unpaid":false}}""")));
        Assert.False(AbsentDayRule.SameEffect(R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}"""), R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":26,"kinds":["no_punch"]}}""")));
        Assert.False(AbsentDayRule.SameEffect(R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}"""), R("""{"absentDays":{"unpaid":true,"from":"2027-04-01","divisor":30,"kinds":["no_punch"]}}""")));
        Assert.False(AbsentDayRule.SameEffect(null, R("""{"absentDays":{"unpaid":true,"from":"2027-03-02","divisor":30,"kinds":["no_punch"]}}""")));
    }

    [Fact]
    public void FR_HRM_PAY_11_G1_the_absent_deduction_stops_validation_until_approved_with_its_own_permission_and_a_recalculation_asks_again()
    {
        string[] stored = [PayFlags.AbsentDeduction];
        Assert.True(PayFlags.Stops(PayFlags.AbsentDeduction));
        Assert.False(PayFlags.IsBlocking(PayFlags.AbsentDeduction));
        Assert.Equal([PayFlags.AbsentDeduction], PayFlags.Open(stored));
        Assert.Equal(PayRunPermissions.AbsentDeductionApprove, PayFlags.ApprovalPermission(PayFlags.AbsentDeduction));
        Assert.Null(PayFlags.ApprovalPermission(PayFlags.NoAttendance));

        string[] approved = [PayFlags.AbsentDeduction, PayFlags.AcceptedPrefix + PayFlags.AbsentDeduction];
        Assert.Empty(PayFlags.Open(approved));
        Assert.Equal([PayFlags.AbsentDeduction], PayFlags.ApprovedOf(approved));
        Assert.Empty(PayFlags.AcceptedOf(approved)); // an approval is not an override
        Assert.Equal(approved, PayFlags.Merge([PayFlags.AbsentDeduction], approved)); // validation again keeps the approval while the flag stands
        Assert.Empty(PayFlags.Merge([], approved));                                     // nothing left to approve: the approval falls away
        Assert.Contains(PayFlags.AbsentDeduction, PayFlags.All);
    }

    // ------------------------------------------------------------------ G4 yearly overtime cap (FR-HRM-ATT-12)

    [Fact]
    public void FR_HRM_ATT_12_G4_a_yearly_cap_over_every_day_type_takes_the_approval_down_after_the_daily_and_monthly_caps()
    {
        var rule = new OvertimeRule(1.5m, OvertimeRule.Post, 120, 600, null, false, OvertimeRule.Pay, null, null);
        var year = new OvertimeYearCap(1000, 7); // TEST: 1,000 minutes in a year starting in July
        Assert.Equal((new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30)), year.Year(new DateOnly(2027, 3, 15)));
        Assert.Equal((new DateOnly(2027, 7, 1), new DateOnly(2028, 6, 30)), year.Year(new DateOnly(2027, 7, 1)));
        Assert.Equal(new OvertimeApproval(50, LatenessAndOvertime.CappedAnnual), LatenessAndOvertime.Approvable(90, null, rule, 0, year, 950));
        Assert.Equal(new OvertimeApproval(0, LatenessAndOvertime.CappedAnnual), LatenessAndOvertime.Approvable(90, null, rule, 0, year, 1000));
        Assert.Equal(new OvertimeApproval(90, null), LatenessAndOvertime.Approvable(90, null, rule, 0, year, 100));
        Assert.Equal(new OvertimeApproval(90, null), LatenessAndOvertime.Approvable(90, null, rule, 0)); // no yearly cap: unchanged behaviour
        Assert.Equal(new OvertimeApproval(40, LatenessAndOvertime.CappedMonthly), LatenessAndOvertime.Approvable(90, null, rule, 560, year, 0));

        const string Shape = """{"overtime":{"working":{"multiplier":1.5,"approval":"post","compensation":"pay","countBeforeShift":false,"monthlyCapMinutes":600}%EXTRA%}}""";
        Assert.Equal([AttendancePolicy.YearStartRequired], AttendancePolicy.Check(J(Shape.Replace("%EXTRA%", ""","annualCapMinutes":1000""", StringComparison.Ordinal)))["overtime.yearStartMonth"]);
        Assert.Equal([AttendancePolicy.YearStartUnused], AttendancePolicy.Check(J(Shape.Replace("%EXTRA%", ""","yearStartMonth":7""", StringComparison.Ordinal)))["overtime.yearStartMonth"]);
        Assert.Equal([AttendancePolicy.AnnualBelowMonthly], AttendancePolicy.Check(J(Shape.Replace("%EXTRA%", ""","annualCapMinutes":500,"yearStartMonth":7""", StringComparison.Ordinal)))["overtime.annualCapMinutes"]);
        Assert.Empty(AttendancePolicy.Check(J(Shape.Replace("%EXTRA%", ""","annualCapMinutes":1000,"yearStartMonth":7""", StringComparison.Ordinal))));
    }

    // ------------------------------------------------------------------ G5 weekly compliance recurrence (FR-HRM-CPL-01)

    [Theory]
    [InlineData("""{"frequency":"weekly","weekEndsOn":7,"dueDaysAfter":7}""", true)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":1,"dueDaysAfter":0}""", true)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":0,"dueDaysAfter":7}""", false)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":8,"dueDaysAfter":7}""", false)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":7,"dueDaysAfter":61}""", false)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":7}""", false)]
    [InlineData("""{"frequency":"weekly","weekEndsOn":7,"dueDaysAfter":7,"dueDay":15}""", false)]
    [InlineData("""{"frequency":"monthly","weekEndsOn":7,"dueMonthsAfter":1,"dueDay":15}""", false)]
    public void FR_HRM_CPL_01_G5_a_weekly_recurrence_names_the_last_day_of_the_week_and_the_days_after_it(string json, bool valid) =>
        Assert.Equal(valid, ComplianceRules.ParseRecurrence(J(json)).Value is not null);

    [Fact]
    public void FR_HRM_CPL_01_G5_each_week_ending_on_the_chosen_day_is_one_period_due_the_stated_days_after_it()
    {
        // TEST: weeks ending on Sunday (7), due 7 days later; due dates in March 2027.
        var r = ComplianceRules.ParseRecurrence(J("""{"frequency":"weekly","weekEndsOn":7,"dueDaysAfter":7}""")).Value!;
        var periods = ComplianceRules.Periods(r, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 31), null, null);
        Assert.Equal(["W2027-02-28", "W2027-03-07", "W2027-03-14", "W2027-03-21"], periods.Select(p => p.Label));
        Assert.All(periods, p => Assert.Equal(DayOfWeek.Sunday, p.End.DayOfWeek));
        Assert.All(periods, p => Assert.Equal(6, p.End.DayNumber - p.Start.DayNumber));
        Assert.All(periods, p => Assert.Equal(p.End.AddDays(7), p.Due));
        Assert.Equal(new DateOnly(2027, 2, 22), periods[0].Start);
        Assert.Equal(["W2027-03-14", "W2027-03-21"], ComplianceRules.Periods(r, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 31), new DateOnly(2027, 3, 10), null).Select(p => p.Label));
        Assert.Equal("W2027-03-14", ComplianceRules.Label(r, new DateOnly(2027, 3, 8)));
        Assert.Equal("""{"frequency":"weekly","weekEndsOn":7,"dueDaysAfter":7}""", ComplianceRules.ToJson(r).GetRawText());

        // An admin changes the week to end on Friday (5) with 3 days: the periods follow the new value.
        var friday = ComplianceRules.ParseRecurrence(J("""{"frequency":"weekly","weekEndsOn":5,"dueDaysAfter":3}""")).Value!;
        var fridays = ComplianceRules.Periods(friday, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 31), null, null);
        Assert.All(fridays, p => Assert.Equal(DayOfWeek.Friday, p.End.DayOfWeek));
        Assert.Equal(new DateOnly(2027, 3, 1), fridays[0].Due); // week ending Friday 26 February 2027, due Monday 1 March
    }

    // ------------------------------------------------------------------ G8 deduction limit (FR-HRM-PAY-11)

    private static LimitLine L(string code, string kind, decimal amount, bool arrears = false, string? flag = null) =>
        new(code, kind, amount, arrears, flag is null ? new Dictionary<string, bool>() : new Dictionary<string, bool> { [flag] = true });

    [Fact]
    public void FR_HRM_PAY_11_G8_counted_deductions_above_the_companys_share_of_gross_raise_the_limit_flag()
    {
        // TEST shares 50 and 75: the customer's values.
        List<LimitLine> lines = [L("BASIC", "earning", 30000m), L("TAX", "deduction", 3000m), L("LOAN", "deduction", 12000m), L("COOP", "deduction", 1000m)];
        var within = PayLimitRules.DeductionLimit(lines, ["TAX"], [], 50m, 0m)!;
        Assert.Equal((13000m, 30000m, 50m, false), (within.Deductions, within.Gross, within.Percent, within.Above));
        Assert.True(PayLimitRules.DeductionLimit(lines, [], [], 50m, 0m)!.Above); // tax counted: 16,000 > 15,000
        Assert.True(PayLimitRules.DeductionLimit(lines, ["tax"], [], 40m, 0m)!.Above); // codes compare without case
        var higher = PayLimitRules.DeductionLimit(lines, [], ["COOP"], 50m, 75m)!;
        Assert.Equal((75m, false), (higher.Percent, higher.Above)); // a listed component in the pay: the higher share
        Assert.Equal(50m, PayLimitRules.DeductionLimit([.. lines.Where(l => l.Code != "COOP")], [], ["COOP"], 50m, 75m)!.Percent);
        Assert.Null(PayLimitRules.DeductionLimit(lines, [], [], 0m, 0m)); // not set: no check
        Assert.True(PayLimitRules.DeductionLimit([L("LOAN", "deduction", 1m)], [], [], 50m, 0m)!.Above); // no gross at all
        Assert.False(PayLimitRules.DeductionLimit([L("BASIC", "earning", 100m), L("X", "deduction", 50m)], [], [], 50m, 0m)!.Above); // exactly the share

        // Review S1.54b finding 3 (ruling CR-126 S1.54b detail h): both checks apply to regular runs only.
        Assert.True(PayLimitRules.AppliesTo(PayRunKinds.Regular));
        Assert.All([PayRunKinds.FinalSettlement, PayRunKinds.Correction, PayRunKinds.Bonus, PayRunKinds.Advance], k => Assert.False(PayLimitRules.AppliesTo(k)));
    }

    // ------------------------------------------------------------------ G9 minimum wage (FR-HRM-PAY-11)

    [Fact]
    public void FR_HRM_PAY_11_G9_the_wage_is_this_periods_flagged_earnings_compared_with_the_regions_minimum_scaled_by_paid_days()
    {
        // TEST minimum 37,000 for a 31-day month.
        List<LimitLine> lines = [L("BASIC", "earning", 30000m, flag: "test_min_wage"), L("HRA", "earning", 10000m), L("BASIC", "earning", 5000m, arrears: true, flag: "test_min_wage"), L("LOAN", "deduction", 900m)];
        var flagged = PayLimitRules.MinimumWage(lines, "test_min_wage", 37000m, PayLimitRules.ProrationPaidDays, 31m, 31);
        Assert.Equal((30000m, 37000m, true), (flagged.Wage, flagged.Minimum, flagged.Below)); // arrears never count
        var all = PayLimitRules.MinimumWage(lines, "", 37000m, PayLimitRules.ProrationPaidDays, 31m, 31);
        Assert.Equal((40000m, false), (all.Wage, all.Below));
        var part = PayLimitRules.MinimumWage(lines, "test_min_wage", 37000m, PayLimitRules.ProrationPaidDays, 15m, 31);
        Assert.Equal((17903.2258m, false), (part.Minimum, part.Below)); // 37,000 x 15 / 31
        Assert.True(PayLimitRules.MinimumWage(lines, "test_min_wage", 37000m, PayLimitRules.ProrationNone, 15m, 31).Below);
        // An admin enters a new minimum (a new table version): the next check uses it.
        Assert.False(PayLimitRules.MinimumWage(lines, "test_min_wage", 30000m, PayLimitRules.ProrationPaidDays, 31m, 31).Below);
    }
}
