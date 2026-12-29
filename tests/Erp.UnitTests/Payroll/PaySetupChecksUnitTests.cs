using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The pure set-up checks of slice G6 (CR-233, R-3281 to R-3283): each says something exactly when the set-up cannot be right and is silent otherwise. Every word, rate and table here is a TEST value.
/// </summary>
public sealed class PaySetupChecksUnitTests
{
    private static readonly DateOnly Start = new(2027, 3, 1);
    private static readonly DateOnly End = new(2027, 3, 31);
    private static readonly Guid Structure = Guid.CreateVersion7();
    private static readonly Guid Employment = Guid.CreateVersion7();

    // ------------------------------------------------------------------ A7: quantities nothing reads (FR-HRM-PAY-07)

    [Theory]
    [InlineData(PayInputNames.OvertimeHours, PayFlags.OvertimeNotPaid)]
    [InlineData(PayInputNames.AdjustmentOvertimeMinutes, PayFlags.OvertimeNotPaid)]
    [InlineData(PayInputNames.LateDeductions, PayFlags.LatenessNotDeducted)]
    [InlineData(PayInputNames.UnpaidLeaveHours, PayFlags.UnpaidLeaveNotDeducted)]
    [InlineData(PayInputNames.UnpaidAbsentDays, PayFlags.AbsenceNotDeducted)]
    [InlineData(PayInputNames.LeaveEncashmentDays, PayFlags.LeavePayoutNotPaid)]
    [InlineData(PayInputNames.LeaveEncashmentHours, PayFlags.LeavePayoutNotPaid)]
    public void G6_FR_HRM_PAY_07_a_quantity_of_the_month_that_no_part_of_the_salary_reads_is_named_and_one_that_is_read_is_not(string name, string flag)
    {
        var plain = new Pay().Part("BASIC", "earning");
        Assert.Empty(Unread(plain.Snapshot())); // nothing given
        Assert.Equal([flag], Unread(plain.Given(name, 3m).Snapshot()));

        // Read in the formula of a paying part, even in a branch that gives nothing this month.
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Part("EXTRA", "deduction", formula: $"if(${name} > 100, 5, 0)").Given(name, 3m).Snapshot()));

        // Read by a line that pays nothing itself: still named. Read there and paid through a part built on it: silent.
        var shown = new Pay().Part("BASIC", "earning").Part("SHOWN", "informational", formula: $"${name} * 10").Given(name, 3m);
        Assert.Equal([flag], Unread(shown.Snapshot()));
        Assert.Empty(Unread(shown.Part("PAID", "earning", formula: "SHOWN * 1").Snapshot()));
    }

    [Fact]
    public void G6_FR_HRM_PAY_07_the_minutes_serve_as_well_as_the_hours_and_a_correction_of_a_locked_month_comes_by_itself()
    {
        Assert.Empty(Unread(new Pay().Part("OT", "earning", formula: "$overtime_minutes * 2").Given(PayInputNames.OvertimeHours, 3m).Given(PayInputNames.OvertimeMinutes, 180m).Snapshot()));
        Assert.Empty(Unread(new Pay().Part("LATE", "deduction", formula: "$late_deduction_minutes * 2").Given(PayInputNames.LateDeductions, 1m).Given(PayInputNames.LateDeductionMinutes, 20m).Snapshot()));

        // Overtime added to a locked month: the difference of that month pays it when the salary reads overtime (S1.39a). Overtime taken back is no money owed.
        Assert.Empty(Unread(new Pay().Part("OT", "earning", formula: "$overtime_hours * 2").Given(PayInputNames.AdjustmentOvertimeMinutes, 60m).Snapshot()));
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.AdjustmentOvertimeMinutes, -60m).Snapshot()));

        // Leave paid out in days is not read by a part that pays hours.
        Assert.Equal([PayFlags.LeavePayoutNotPaid], Unread(new Pay().Part("OUT", "earning", formula: "$leave_encashment_hours * 2").Given(PayInputNames.LeaveEncashmentDays, 2m).Snapshot()));
    }

    [Fact]
    public void G6_FR_HRM_PAY_07_unpaid_leave_in_days_is_named_only_when_nothing_in_the_salary_follows_the_days()
    {
        IReadOnlyList<string> Of(Pay p) => Unread(p.Given(PayInputNames.UnpaidLeaveDays, 2m).Snapshot());
        Assert.Equal([PayFlags.UnpaidLeaveNotDeducted], Of(new Pay().Part("BASIC", "earning"))); // a fixed amount in full
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", proRata: "calendar_days")));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", proRata: "fixed_30")));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", method: "per_day")));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", method: "attendance_linked")));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", formula: "1000 * $paid_days")));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning").Part("LEAVE", "deduction", formula: "BASIC / 30 * $unpaid_leave_days")));
        Assert.Equal([PayFlags.UnpaidLeaveNotDeducted], Of(new Pay().Part("BASIC", "earning").Part("COMPANY", "employer_contribution", proRata: "calendar_days"))); // the employer's cost deducts nothing
    }

    [Fact]
    public void G6_FR_HRM_PAY_07_absent_days_alone_other_runs_and_days_outside_the_employment_are_never_named()
    {
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.AbsentDays, 4m).Given(PayInputNames.WorkedDays, 18m).Given(PayInputNames.WorkedHours, 150m).Snapshot())); // R-175
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.OvertimeHours, 4m).Snapshot() with { Scope = PayMemberScopes.Inputs }));
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.OvertimeHours, 4m).Snapshot() with { Scope = PayMemberScopes.EarlySalary }));
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.OvertimeHours, 4m, End).Snapshot() with { Employment = new(Employment, "permanent", Start, null, [new DateRange(Start, End.AddDays(-5))]) }));
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning").Given(PayInputNames.OvertimeHours, 4m).Snapshot() with { Compensation = [] })); // not calculated: said elsewhere
    }

    [Fact]
    public void G6_FR_HRM_PAY_07_the_salary_of_the_last_paid_day_counts_because_the_engine_takes_hours_from_it()
    {
        // The part that reads overtime left the structure on the 16th: the engine takes the last segment's value of such a part, so the month's overtime pays nothing.
        var ended = new Pay().Part("BASIC", "earning").Part("OT", "earning", formula: "$overtime_hours * 10", until: Start.AddDays(15)).Given(PayInputNames.OvertimeHours, 4m).Snapshot();
        Assert.Equal([PayFlags.OvertimeNotPaid], Unread(ended));
        var worked = PayEngine.Calculate(ended with { EngineVersion = PayEngine.Version }, []);
        Assert.DoesNotContain(worked.Lines, l => l.Code == "OT"); // the warning says what the calculation did

        // A salary that ends inside the period is judged by its last day.
        var left = new Pay().Part("BASIC", "earning").Part("OT", "earning", formula: "$overtime_hours * 10").Given(PayInputNames.OvertimeHours, 4m).Snapshot();
        Assert.Empty(Unread(left with { Compensation = [left.Compensation[0] with { ValidTo = Start.AddDays(10) }] }));
    }

    [Fact]
    public void G6_R3491_FR_HRM_PAY_07_an_absent_day_was_never_paid_by_a_salary_that_follows_the_days_or_hours_worked()
    {
        IReadOnlyList<string> Of(Pay p, params (string, decimal)[] paid) => Unread(p.Given(PayInputNames.WorkedDays, 20m).Given(PayInputNames.UnpaidAbsentDays, 2m).Snapshot(), paid);
        foreach (var basic in new[] { new Pay().Part("BASIC", "earning", method: "attendance_linked"), new Pay().Part("BASIC", "earning", method: "per_hour"), new Pay().Part("BASIC", "earning", formula: "100 * $worked_days") })
        {
            Assert.Empty(Of(basic));
            Assert.False(PaySetupChecks.DeductsAbsence(basic.Snapshot())); // so nobody is asked to approve a deduction either
        }

        // Days paid and a rule for part of a period keep the absent day; a deduction reads it.
        Assert.Equal([PayFlags.AbsenceNotDeducted], Of(new Pay().Part("BASIC", "earning", proRata: "calendar_days")));
        Assert.Equal([PayFlags.AbsenceNotDeducted], Of(new Pay().Part("BASIC", "earning", method: "per_day")));
        var deducted = new Pay().Part("BASIC", "earning").Part("ABSENT", "deduction", formula: "BASIC / 30 * $unpaid_absent_days");
        Assert.Empty(Of(deducted));
        Assert.True(PaySetupChecks.DeductsAbsence(deducted.Snapshot()));

        // A meal allowance by the days worked says nothing about a basic salary paid in full.
        Assert.Equal([PayFlags.AbsenceNotDeducted], Of(new Pay().Part("BASIC", "earning").Part("MEAL", "earning", formula: "10 * $worked_days"), ("BASIC", 30_000m)));

        // Not a single day was worked: the salary of a whole month, not the zero of this one, is compared with the fixed allowance.
        Assert.Empty(Unread(new Pay().Part("BASIC", "earning", method: "attendance_linked").Part("PHONE", "earning").Given(PayInputNames.UnpaidAbsentDays, 22m).Snapshot(), ("BASIC", 20_000m), ("PHONE", 500m)));
    }

    [Fact]
    public void G6_R3491_FR_HRM_PAY_07_overtime_paid_with_the_hours_worked_is_named_only_when_an_extra_rate_is_missing()
    {
        IReadOnlyList<string> Of(Pay p, decimal weighted, params (string, decimal)[] paid) =>
            Unread(p.Given(PayInputNames.WorkedDays, 20m).Given(PayInputNames.OvertimeHours, weighted).Given(PayInputNames.OvertimeMinutes, 180m).Snapshot(), paid);
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", method: "per_hour"), 3m));
        Assert.Equal([PayFlags.OvertimeNotPaid], Of(new Pay().Part("BASIC", "earning", method: "per_hour"), 6m)); // twice the rate was approved
        Assert.Equal([PayFlags.OvertimeNotPaid], Of(new Pay().Part("BASIC", "earning"), 3m));
        Assert.Equal([PayFlags.OvertimeNotPaid], Of(new Pay().Part("BASIC", "earning").Part("BONUS", "earning", method: "per_hour"), 3m, ("BASIC", 30_000m), ("BONUS", 5m)));
    }

    [Fact]
    public void G6_R3495_FR_HRM_PAY_07_a_part_that_never_gets_smaller_or_a_small_one_does_not_silence_unpaid_leave()
    {
        IReadOnlyList<string> Of(Pay p, decimal days, params (string, decimal)[] paid) => Unread(p.Given(PayInputNames.UnpaidLeaveDays, days).Snapshot(), paid);
        string[] named = [PayFlags.UnpaidLeaveNotDeducted];
        Assert.Equal(named, Of(new Pay().Part("BASIC", "earning").Part("TAX", "deduction", proRata: "calendar_days", flags: Flags(("statutory", true), ("income_tax", true))), 10m)); // worked out by law
        Assert.Equal(named, Of(new Pay().Part("BASIC", "earning").Part("BY_LAW", "earning", proRata: "calendar_days", flags: Flags(("statutory", true))), 10m));
        Assert.Equal(named, Of(new Pay().Part("BASIC", "earning").Part("ENTERED", "earning", method: "manual", proRata: "calendar_days"), 10m));
        Assert.Equal(named, Of(new Pay().Part("BASIC", "earning").Part("SMALL", "earning", proRata: "calendar_days"), 10m, ("SMALL", 1m)));

        // The basic salary follows the days and a smaller allowance does not: that is a choice, also in a month nearly or wholly away.
        Pay Usual() => new Pay().Part("BASIC", "earning", proRata: "calendar_days").Part("PHONE", "earning");
        Assert.Empty(Of(Usual(), 10m, ("BASIC", 30_000m), ("PHONE", 5_000m)));
        Assert.Empty(Of(Usual(), 30m, ("BASIC", 30_000m), ("PHONE", 5_000m)));
        Assert.Empty(Of(Usual(), 31m, ("BASIC", 30_000m), ("PHONE", 5_000m)));
        Assert.Empty(Of(new Pay().Part("BASIC", "earning", method: "per_day").Part("PHONE", "earning"), 31m, ("PHONE", 5_000m)));
    }

    /// <summary>R-3495a (the re-check of G6): which part is the main pay is a question about the salary, not about this month.</summary>
    [Fact]
    public void G6_R3495a_FR_HRM_PAY_07_pay_typed_for_the_month_overtime_and_a_long_leave_do_not_decide_which_part_is_the_main_pay()
    {
        string[] leave = [PayFlags.UnpaidLeaveNotDeducted], absence = [PayFlags.AbsenceNotDeducted];
        IReadOnlyList<string> Away(Pay p, decimal unpaidLeave, decimal absent, params (string, decimal)[] salary) =>
            Unread(p.Given(PayInputNames.WorkedDays, 20m).Given(PayInputNames.WorkedHours, 160m).Given(PayInputNames.UnpaidLeaveDays, unpaidLeave).Given(PayInputNames.UnpaidAbsentDays, absent).Snapshot(), salary);

        // Piece work as the only pay: nothing stands, so nothing is said.
        Pay Pieces() => new Pay().Part("PIECES", "earning", method: "manual").Typed("PIECES", 25_000m);
        Assert.Empty(Away(Pieces(), 0m, 1m));
        Assert.Empty(Away(Pieces(), 2m, 0m));

        // A salary that follows the days, and more typed in for the month than it gives.
        Pay Seller(string? method, string proRata) => new Pay().Part("BASIC", "earning", method: method, proRata: proRata).Part("TYPED", "earning", method: "manual").Typed("TYPED", 60_000m);
        Assert.Empty(Away(Seller("attendance_linked", "none"), 2m, 0m, ("BASIC", 20_000m)));
        Assert.Empty(Away(Seller("attendance_linked", "none"), 0m, 1m, ("BASIC", 20_000m)));
        Assert.Empty(Away(Seller(null, "calendar_days"), 5m, 0m, ("BASIC", 30_000m)));
        Assert.Empty(Away(new Pay().Part("BASIC", "earning", proRata: "calendar_days").Typed("BASIC", 5_000m).Part("OT", "earning", formula: "$overtime_hours * 500").Given(PayInputNames.OvertimeHours, 24m), 5m, 0m, ("BASIC", 10_000m)));

        // The other way round: what is typed says nothing for a salary paid in full, whatever rule its part carries, and also when it is typed on the salary's own part.
        Assert.Equal(leave, Away(Seller(null, "none"), 5m, 0m, ("BASIC", 30_000m)));
        Assert.Equal(leave, Away(new Pay().Part("BASIC", "earning").Part("TYPED", "earning", method: "manual", proRata: "calendar_days").Typed("TYPED", 60_000m), 5m, 0m, ("BASIC", 30_000m)));
        Assert.Equal(leave, Away(new Pay().Part("BASIC", "earning").Part("SMALL", "earning", proRata: "calendar_days").Typed("SMALL", 60_000m), 5m, 0m, ("BASIC", 30_000m), ("SMALL", 1m)));

        // A whole month of unpaid leave: a basic salary by formula or by percentage of a total follows the days as a plain amount does.
        Pay Long(Pay p) => p.Part("PHONE", "earning").Given(PayInputNames.UnpaidLeaveDays, 31m);
        var total = new Pay().Part("GROSS", "informational");
        Assert.Empty(Unread(Long(total.Part("BASIC", "earning", formula: "GROSS * 0.6", proRata: "calendar_days")).Snapshot(), ("GROSS", 50_000m), ("PHONE", 3_000m)));
        Assert.Empty(Unread(Long(new Pay().Part("GROSS", "informational").Part("BASIC", "earning", method: "percent_of", proRata: "calendar_days", of: "GROSS", percent: 60m)).Snapshot(), ("GROSS", 50_000m), ("PHONE", 3_000m)));
        Assert.Equal(leave, Unread(Long(new Pay().Part("GROSS", "informational").Part("BASIC", "earning", method: "percent_of", of: "GROSS", percent: 60m)).Snapshot(), ("GROSS", 50_000m), ("PHONE", 3_000m)));

        // Absent for the whole month: a fixed salary is paid in full, whatever the meal allowance per day worked would be, and an hourly pay is the main pay beside a small fixed allowance.
        Pay Absent(Pay p) => p.Given(PayInputNames.UnpaidAbsentDays, 22m);
        Assert.Equal(absence, Unread(Absent(new Pay().Part("BASIC", "earning").Part("MEAL", "earning", method: "per_day")).Snapshot(), ("BASIC", 30_000m), ("MEAL", 200m)));
        Assert.Equal(absence, Unread(Absent(new Pay().Part("BASIC", "earning").Part("MEAL", "earning", formula: "200 * $worked_days")).Snapshot(), ("BASIC", 30_000m)));
        Assert.Empty(Unread(Absent(new Pay().Part("BASIC", "earning", method: "per_hour").Part("PHONE", "earning")).Snapshot(), ("BASIC", 150m), ("PHONE", 3_000m)));

        // Somebody who joined on the 25th: the salary of a whole month decides, not the few days.
        var joined = new Pay().Part("BASIC", "earning", proRata: "calendar_days").Part("PHONE", "earning").Given(PayInputNames.UnpaidLeaveDays, 1m, End).Snapshot();
        joined = joined with { Employment = new(Employment, "permanent", Start.AddDays(24), null, [new DateRange(Start.AddDays(24), End)]), Compensation = [joined.Compensation[0] with { ValidFrom = Start.AddDays(24) }] };
        Assert.Empty(Unread(joined, ("BASIC", 30_000m), ("PHONE", 10_000m)));
    }

    [Fact]
    public void G6_R3493_FR_HRM_PAY_07_days_of_the_employment_in_no_pay_group_are_seen_and_days_in_another_group_are_no_gap()
    {
        var (mine, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var person = new Pay().Part("BASIC", "earning").Snapshot();
        bool Gap(DateOnly? joined, DateOnly? left, params (int From, int? To, Guid? Group)[] parts) => PaySetupChecks.HasDaysWithoutPayGroup(person with
        {
            Employment = person.Employment with { JoiningDate = joined ?? Start.AddYears(-1), SeparationDate = left },
            Assignments = [.. parts.Select(p => new SnapshotAssignment(Guid.CreateVersion7(), Start.AddDays(p.From), p.To is { } to ? Start.AddDays(to) : null, Guid.Empty, Guid.Empty, null, null, null, p.Group, JsonDocument.Parse("[]").RootElement))],
        });
        Assert.False(Gap(null, null, (-300, null, mine)));
        Assert.False(Gap(null, null, (-300, 10, other), (10, null, mine)));
        Assert.True(Gap(null, null, (-300, 19, null), (19, null, mine)));  // put in the group on the 20th
        Assert.True(Gap(null, null, (-300, 10, mine), (10, null, null)));
        Assert.True(Gap(null, null, (-300, 5, mine), (5, 8, null), (8, null, mine)));
        Assert.True(Gap(null, null, (-300, 30, mine)));                    // the last day of the month
        Assert.False(Gap(Start.AddDays(19), null, (19, null, mine)));      // joined on that day
        Assert.False(Gap(null, Start.AddDays(9), (-300, 10, mine)));       // left on the last day in the group
        Assert.False(PaySetupChecks.HasDaysWithoutPayGroup(person with { Scope = PayMemberScopes.Inputs }));
    }

    // ------------------------------------------------------------------ A9: tax (FR-HRM-PAY-02)

    [Fact]
    public void G6_FR_HRM_PAY_02_a_salary_has_income_tax_only_with_a_part_that_payroll_works_out()
    {
        Assert.False(PaySetupChecks.HasIncomeTax(new Pay().Part("BASIC", "earning").Snapshot()));
        Assert.True(PaySetupChecks.HasIncomeTax(new Pay().Part("BASIC", "earning").Part("TAX", "deduction", flags: Flags(("statutory", true), ("income_tax", true))).Snapshot()));
        Assert.False(PaySetupChecks.HasIncomeTax(new Pay().Part("TAX", "deduction", flags: Flags(("income_tax", true))).Snapshot())); // an ordinary amount that looks like tax (R-415)
        Assert.True(PaySetupChecks.HasIncomeTax(new Pay().Part("BASIC", "earning").Snapshot() with { Compensation = [] })); // no salary: nothing to say
    }

    [Fact]
    public void G6_FR_HRM_PAY_02_an_earning_the_tax_rule_has_no_word_for_is_named_unless_somebody_said_no_on_purpose()
    {
        var rule = new TaxRule(7, "tax_year_start", "test.slab", ["taxable"], ["relief"], ["test_free"], "remaining_months_equal", [], new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            new TaxIrregularRule([new("test_gift", TaxIrregular.Exempt, null), new("test_award", TaxIrregular.InMonth, null)], new(TaxIrregular.InMonth, null)));
        var pay = new Pay()
            .Part("GOOD", "earning", flags: Flags(("taxable", true)))
            .Part("LESS", "earning", flags: Flags(("relief", true)))
            .Part("FREE", "earning", flags: Flags(("test_free", true)))
            .Part("SAID_NO", "earning", flags: Flags(("taxable", false)))
            .Part("GIFT", "earning", kind: "test_gift")
            .Part("BARE", "earning")
            .Part("MISSPELT", "earning", flags: Flags(("taxabel", true)))
            .Part("AWARD", "earning", kind: "test_award") // the kind says how, not whether, it is taxed
            .Part("TRAVEL", "reimbursement")
            .Part("CANTEEN", "deduction")
            .Part("NOTHING", "earning")
            .Part("OLD", "earning");
        var snapshot = pay.Snapshot();
        var lines = snapshot.Components.Select(c => new SetupLine(c.ComponentId, c.Code, c.Kind, c.Code == "NOTHING" ? 0m : 100m, c.Code == "OLD" ? Start.AddMonths(-1) : null)).ToList();
        Assert.Equal(["AWARD", "BARE", "MISSPELT"], PaySetupChecks.WithoutTaxWord(snapshot, rule, lines));

        // What is named is what the calculator leaves out: none of the three is in the taxable income.
        foreach (var code in new[] { "AWARD", "BARE", "MISSPELT" })
        {
            Assert.Equal(0, TaxCalculation.Sign(rule, snapshot.Components.Single(c => c.Code == code).Versions[0].Flags.Where(f => f.Value).Select(f => f.Key)));
        }
    }

    [Fact]
    public void G6_FR_HRM_PAY_02_a_part_marked_tax_or_contribution_without_worked_out_by_law_is_refused()
    {
        Assert.True(ComponentRules.LooksStatutory(Flags(("income_tax", true))));
        Assert.True(ComponentRules.LooksStatutory(Flags(("contribution", true), ("statutory", false))));
        Assert.False(ComponentRules.LooksStatutory(Flags(("income_tax", true), ("statutory", true))));
        Assert.False(ComponentRules.LooksStatutory(Flags(("income_tax", false), ("taxable", true))));
        Assert.False(ComponentRules.LooksStatutory(Flags()));
    }

    // ------------------------------------------------------------------ A8: monthly amounts (FR-HRM-PAY-01)

    [Fact]
    public void G6_FR_HRM_PAY_01_a_contribution_from_an_amount_table_uses_a_monthly_amount_and_one_by_rate_does_not()
    {
        bool Uses(string registration, string baseMethod, string ceilingMethod, decimal amount, string? scope = null)
        {
            var scheme = new ContributionScheme("statutory", false, baseMethod == "table" ? new("table", [], [], "test.base", "none") : new("components", ["test_base"], [], null, null),
                ceilingMethod == "table" ? new("table", "test.top", "none") : new("none", null, null), new("rate", "test.rate", "SHARE", null), new("none", null, null, null), 1m, "half_up", false);
            var snapshot = new Pay().Part("BASIC", "earning").Part("SHARE", "deduction", flags: Flags(("statutory", true), ("contribution", true))).Snapshot() with
            {
                Scope = scope,
                Statutory = new Dictionary<string, JsonElement> { ["contribution"] = JsonSerializer.SerializeToElement(new ContributionFrozen(End, null, null, [new("TEST_SCHEME", null, scheme, registration, null, [], null, null)]), PaySnapshotCodec.Options) },
            };
            var share = snapshot.Components.Single(c => c.Code == "SHARE");
            return PaySetupChecks.UsesMonthlyAmount(snapshot, amount == 0m ? [] : [new SetupLine(share.ComponentId, share.Code, share.Kind, amount, null)]);
        }

        Assert.True(Uses(ContributionFrozenScheme.Applicable, "table", "none", 370m));
        Assert.True(Uses(ContributionFrozenScheme.Applicable, "components", "table", 370m)); // a ceiling per month over the pay of a week
        Assert.False(Uses(ContributionFrozenScheme.Applicable, "components", "none", 370m));
        Assert.False(Uses(ContributionFrozenScheme.Exempt, "table", "none", 0m));
        Assert.False(Uses(ContributionFrozenScheme.NotRegistered, "table", "table", 0m));
        Assert.False(Uses(ContributionFrozenScheme.Applicable, "table", "none", 0m)); // nothing was taken
        Assert.True(Uses(ContributionFrozenScheme.Applicable, "table", "none", 0m, PayMemberScopes.EarlySalary)); // the early payment is a share of a net worked out with it
        Assert.False(PaySetupChecks.UsesMonthlyAmount(new Pay().Part("BASIC", "earning").Snapshot(), []));
    }

    // ------------------------------------------------------------------ the flags themselves (FR-HRM-PAY-11)

    [Fact]
    public void G6_FR_HRM_PAY_11_an_acceptance_covers_the_pay_parts_it_named_and_falls_away_when_another_is_named()
    {
        string[] accepted = [PayFlags.TaxWordMissing, PayFlags.TaxWordPart("FUEL"), PayFlags.AcceptedPrefix + PayFlags.TaxWordMissing];
        Assert.Equal(["FUEL"], PayFlags.TaxWordParts(accepted));
        Assert.Equal(accepted, PayFlags.Merge([PayFlags.TaxWordMissing, PayFlags.TaxWordPart("FUEL")], accepted));
        var more = PayFlags.Merge([PayFlags.TaxWordMissing, PayFlags.TaxWordPart("FUEL"), PayFlags.TaxWordPart("HOUSE")], accepted);
        Assert.Equal([PayFlags.TaxWordMissing], PayFlags.Open(more));
        Assert.Equal([PayFlags.TaxWordMissing, "accepted:tax_word_missing"], PayFlags.WithoutDetails(accepted));

        // One flag's details never cost another flag its acceptance.
        string[] both = [PayFlags.NoAttendance, PayFlags.AcceptedPrefix + PayFlags.NoAttendance];
        Assert.Equal([PayFlags.TaxWordMissing], PayFlags.Open(PayFlags.Merge([PayFlags.NoAttendance, PayFlags.TaxWordMissing, PayFlags.TaxWordPart("FUEL")], both)));
        Assert.DoesNotContain(PayFlags.NotInPayGroup, PayFlags.All); // the person is in no run, so no row ever carries it
    }

    // ------------------------------------------------------------------ B120 (FR-HRM-PAY-05, -07)

    [Fact]
    public void G6_B120_FR_HRM_PAY_05_unpaid_leave_taken_by_a_smaller_part_and_by_a_deduction_of_the_same_part_is_seen()
    {
        bool Twice(Pay pay, string quantity = PayInputNames.UnpaidLeaveDays, decimal given = 2m, decimal deducted = 500m)
        {
            var s = pay.Given(quantity, given).Snapshot();
            return PaySetupChecks.TakesLeaveTwice(s, s.Components.Select(c => new SetupLine(c.ComponentId, c.Code, c.Kind, c.Kind == "deduction" ? deducted : 1_000m, null)));
        }

        const string leave = "BASIC / 30 * $unpaid_leave_days";
        Pay Basic(string proRata) => new Pay().Part("BASIC", "earning", proRata: proRata);
        Assert.True(Twice(Basic("calendar_days").Part("LEAVE", "deduction", formula: leave)));
        Assert.True(Twice(Basic("fixed_30").Part("LEAVE", "deduction", formula: leave)));
        Assert.True(Twice(new Pay().Part("BASIC", "earning", formula: "1000 * $paid_days").Part("LEAVE", "deduction", formula: leave)));
        Assert.True(Twice(new Pay().Part("BASIC", "earning", method: "per_day").Part("LEAVE", "deduction", formula: leave)));

        // Right set-ups: only one of the two; the deduction stands for a part that is paid in full; no such leave; a deduction that took nothing.
        Assert.False(Twice(Basic("none").Part("LEAVE", "deduction", formula: leave)));
        Assert.False(Twice(Basic("calendar_days")));
        Assert.False(Twice(Basic("calendar_days").Part("HOUSE", "earning").Part("LEAVE", "deduction", formula: "HOUSE / 30 * $unpaid_leave_days")));
        Assert.False(Twice(Basic("calendar_days").Part("LEAVE", "deduction", formula: leave), given: 0m));
        Assert.False(Twice(Basic("calendar_days").Part("LEAVE", "deduction", formula: leave), deducted: 0m));
        Assert.False(Twice(Basic("calendar_days").Part("LATE", "deduction", formula: "BASIC / 30 * $late_deductions")));

        // Through a total and through a helper line.
        Assert.True(Twice(Basic("calendar_days").Part("HOUSE", "earning").Part("TOTAL", "informational", formula: "BASIC + HOUSE").Part("LEAVE", "deduction", formula: "TOTAL / 30 * $unpaid_leave_days")));
        Assert.True(Twice(Basic("calendar_days").Part("HELP", "informational", formula: leave).Part("LEAVE", "deduction", formula: "HELP * 1")));

        // An amount for a day that names no part: only when every earning already got smaller.
        Assert.True(Twice(Basic("calendar_days").Part("LEAVE", "deduction", formula: "100 * $unpaid_leave_days")));
        Assert.False(Twice(Basic("calendar_days").Part("HOUSE", "earning").Part("LEAVE", "deduction", formula: "100 * $unpaid_leave_days")));

        // Leave in hours makes only a part paid by the hour smaller; the days of the month do not follow it.
        Assert.True(Twice(new Pay().Part("BASIC", "earning", method: "per_hour").Part("LEAVE", "deduction", formula: "BASIC * $unpaid_leave_hours"), PayInputNames.UnpaidLeaveHours));
        Assert.False(Twice(Basic("calendar_days").Part("LEAVE", "deduction", formula: "BASIC / 240 * $unpaid_leave_hours"), PayInputNames.UnpaidLeaveHours));

        var own = Basic("calendar_days").Part("LEAVE", "deduction", formula: leave).Given(PayInputNames.UnpaidLeaveDays, 2m).Snapshot();
        Assert.False(PaySetupChecks.TakesLeaveTwice(own with { Scope = PayMemberScopes.Inputs }, own.Components.Select(c => new SetupLine(c.ComponentId, c.Code, c.Kind, 5m, null))));
    }

    // ------------------------------------------------------------------ B30 and B37 (FR-HRM-PAY-05, -04)

    [Fact]
    public void G6_FR_HRM_PAY_05_days_of_the_employment_without_a_salary_are_seen_before_between_and_after_salaries()
    {
        var whole = new Pay().Part("BASIC", "earning").Snapshot();
        PaySnapshot With(params (int From, int? To)[] salaries) => whole with
        {
            Compensation = [.. salaries.Select(s => new SnapshotCompensation(Guid.CreateVersion7(), Structure, Start.AddDays(s.From), s.To is { } to ? Start.AddDays(to) : null, "TST", []))],
        };
        Assert.False(PaySetupChecks.HasDaysWithoutSalary(whole));
        Assert.False(PaySetupChecks.HasDaysWithoutSalary(With((-40, 10), (10, null)))); // a raise in the month leaves no day out
        Assert.True(PaySetupChecks.HasDaysWithoutSalary(With((5, null))));
        Assert.True(PaySetupChecks.HasDaysWithoutSalary(With((-40, 10), (12, null))));
        Assert.True(PaySetupChecks.HasDaysWithoutSalary(With((-40, 10))));
        Assert.False(PaySetupChecks.HasDaysWithoutSalary(With((5, null)) with { Employment = whole.Employment with { Employed = [new DateRange(Start.AddDays(5), End)] } })); // joined on that day
        Assert.False(PaySetupChecks.HasDaysWithoutSalary(With((5, null)) with { Scope = PayMemberScopes.Inputs }));
        Assert.False(PaySetupChecks.HasDaysWithoutSalary(whole with { Compensation = [] })); // no salary at all: not calculated, which says more
    }

    [Fact]
    public void G6_FR_HRM_PAY_04_a_structure_with_a_rule_is_meant_only_for_the_grades_or_kinds_it_names()
    {
        var (grade, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var person = new Pay().Part("BASIC", "earning").Snapshot();
        SnapshotAssignment In(Guid? g, DateOnly from, DateOnly? to) => new(Guid.CreateVersion7(), from, to, Guid.Empty, Guid.Empty, null, g, null, null, JsonDocument.Parse("[]").RootElement);
        JsonElement Rule(string json) => JsonDocument.Parse(json).RootElement;
        Assert.True(PaySetupChecks.MeantFor(person, null));
        Assert.True(PaySetupChecks.MeantFor(person, Rule("""{"by": "individual"}""")));
        Assert.True(PaySetupChecks.MeantFor(person, Rule("""{"by": "something_else"}"""))); // a rule nobody can read says nothing against anybody
        Assert.True(PaySetupChecks.MeantFor(person, Rule("""{"by": "employee_type", "employeeTypes": ["permanent", "contract"]}""")));
        Assert.False(PaySetupChecks.MeantFor(person, Rule("""{"by": "employee_type", "employeeTypes": ["contract"]}""")));

        var byGrade = Rule($$"""{"by": "grade", "gradeIds": ["{{grade}}"]}""");
        Assert.False(PaySetupChecks.MeantFor(person, byGrade)); // no grade at all
        Assert.True(PaySetupChecks.MeantFor(person with { Assignments = [In(other, Start.AddYears(-1), Start.AddDays(9)), In(grade, Start.AddDays(9), null)] }, byGrade)); // the grade of the last day counts
        Assert.False(PaySetupChecks.MeantFor(person with { Assignments = [In(grade, Start.AddYears(-1), Start.AddDays(9)), In(other, Start.AddDays(9), null)] }, byGrade));
        Assert.Null(PaySetupChecks.StructureOf(person with { Scope = PayMemberScopes.Inputs }));
        Assert.Equal(Structure, PaySetupChecks.StructureOf(person));
    }

    /// <summary>The quantities named for a salary in which every pay part has the amount (or rate) 1,000, or the one said.</summary>
    private static IReadOnlyList<string> Unread(PaySnapshot s, params (string Code, decimal Amount)[] salary)
    {
        decimal? Of(Guid part) => salary.Where(a => a.Code == s.Components.Single(c => c.ComponentId == part).Code).Select(a => (decimal?)a.Amount).SingleOrDefault();
        return PaySetupChecks.UnreadQuantities(s with { StructureRows = [.. s.StructureRows.Select(r => r with { DefaultAmount = Of(r.ComponentId) ?? r.DefaultAmount })] });
    }

    private static Dictionary<string, bool> Flags(params (string Word, bool On)[] flags) => flags.ToDictionary(f => f.Word, f => f.On, StringComparer.Ordinal);

    /// <summary>A salary of parts in one structure, with the quantities of the month.</summary>
    private sealed class Pay
    {
        private readonly List<SnapshotComponent> _components = [];
        private readonly List<SnapshotStructureRow> _rows = [];
        private readonly List<PayInputItem> _inputs = [];

        public Pay Part(string code, string kindOf, string? method = null, string? formula = null, string proRata = "none", Dictionary<string, bool>? flags = null, string? kind = null, DateOnly? until = null, string? of = null, decimal? percent = null)
        {
            var id = Guid.CreateVersion7();
            _components.Add(new SnapshotComponent(id, code, kindOf, _components.Count, [new SnapshotVersion(Guid.CreateVersion7(), Start.AddYears(-1), null, method ?? (formula is null ? "fixed" : "formula"), formula, of is null ? [] : [_components.Single(c => c.Code == of).ComponentId], null, proRata, null, null, flags ?? [], kind)]));
            _rows.Add(new SnapshotStructureRow(Guid.CreateVersion7(), Structure, id, _rows.Count, 1_000m, percent, false, "TST", Start.AddYears(-1), until));
            return this;
        }

        /// <summary>An amount entered for the month on a part.</summary>
        public Pay Typed(string code, decimal amount)
        {
            _inputs.Add(new PayInputItem(Employment, "pay_inputs", "test", Guid.CreateVersion7(), ComponentId: _components.Single(c => c.Code == code).ComponentId, Amount: amount));
            return this;
        }

        public Pay Given(string name, decimal value, DateOnly? on = null)
        {
            _inputs.Add(new PayInputItem(Employment, "test", "test", null, name, value, on));
            return this;
        }

        public PaySnapshot Snapshot() => new(PayEngine.Version, new SnapshotRun(Guid.Empty, PayRunKinds.Regular, Guid.Empty, Guid.Empty, Guid.Empty, 2026, 9, Start, End, "TST", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Employment, "permanent", Start.AddYears(-1), null, [new DateRange(Start, End)]), [], new SnapshotDays(true, []),
            [new SnapshotCompensation(Guid.Empty, Structure, Start.AddYears(-1), null, "TST", [])], [.. _rows], [.. _components], [], [.. _inputs], [], new Dictionary<string, JsonElement>());
    }
}
