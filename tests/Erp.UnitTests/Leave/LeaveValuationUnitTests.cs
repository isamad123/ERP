using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Leave;

/// <summary>
/// The leave liability value (R-199, R-502; FR-HRM-LVE-10, FR-HRM-PAY-26): one encashment rule for the settlement and the valuation, the settlement's own formula for the money, and never zero
/// for a missing rule. Every policy and number is FICTIONAL and for tests only (AS-4).
/// </summary>
public sealed class LeaveValuationUnitTests
{
    private static readonly Guid Type = Guid.NewGuid();

    private static LeaveTypeRules Rules(bool encash, decimal? cap = null) =>
        new("TA", null, new EntitlementRule("manual", null, null, null, [], "none", "none", null), null, null, cap, null, null, null, null, null, null, null, "none", [], HasEncashment: encash);

    private static SettlementRule Rule(string? leaveFormula, string include = "test_wage") =>
        new(new Dictionary<string, string>(), new SettlementWageRule([include], []), null, leaveFormula is null ? null : new SettlementLeaveRule(leaveFormula), 1m, "half_up");

    private static LeaveEncashmentFrozen Frozen(SettlementRule? rule, string? problem, IReadOnlyList<LeavePayout> payouts, Guid? version, decimal wage = 60_000m) =>
        new("P", version, rule, problem, payouts, null, "TEST", [new SettlementWagePart("BASIC", "earning", ["test_wage"], wage)]);

    private static LeavePayout Payout(decimal balance, decimal units) => new(Type, "TA", "day", 2026, balance, units, "why");

    [Fact]
    public void FR_HRM_LVE_10_the_encashment_decision_is_one_rule_for_no_policy_no_payout_nothing_left_the_cap_and_the_whole_balance()
    {
        Assert.Equal(EncashmentCase.NoRule, LeaveEncashmentRules.Decide(null, 5m).Case);
        Assert.Equal((EncashmentCase.NotPayable, 0m), (LeaveEncashmentRules.Decide(Rules(false), 5m).Case, LeaveEncashmentRules.Decide(Rules(false), 5m).Units));
        Assert.Equal(EncashmentCase.Empty, LeaveEncashmentRules.Decide(Rules(true), 0m).Case);
        Assert.Equal(10m, LeaveEncashmentRules.Decide(Rules(true, 10m), 13m).Units);
        Assert.Equal(7m, LeaveEncashmentRules.Decide(Rules(true, 10m), 7m).Units);
        Assert.Equal(13m, LeaveEncashmentRules.Decide(Rules(true), 13m).Units);
    }

    [Fact]
    public void FR_HRM_PAY_26_the_value_is_the_settlement_formula_on_the_payable_units()
    {
        // TEST ONLY: 10 payable units x 60,000 / 30 = 20,000.
        var value = LeaveValuation.Value(Frozen(Rule("$wage / 30 * $units"), null, [Payout(13m, 10m)], Guid.NewGuid()), []);
        Assert.Equal((LeaveEmployeeValue.Valued, 20_000m, "TEST"), (value.Status, value.Amount, value.CurrencyCode));
    }

    [Fact]
    public void FR_HRM_LVE_10_nothing_payable_is_not_a_liability_and_a_missing_rule_is_never_zero()
    {
        var lapses = LeaveValuation.Value(Frozen(Rule("$wage / 30 * $units"), null, [Payout(5m, 0m)], Guid.NewGuid()), []);
        Assert.Equal((LeaveEmployeeValue.NotPayable, (decimal?)null), (lapses.Status, lapses.Amount));

        var noPolicy = LeaveValuation.Value(Frozen(Rule("$wage / 30 * $units"), null, [Payout(4m, 0m)], Guid.NewGuid()), ["TA"]);
        Assert.Equal((LeaveEmployeeValue.CannotValue, LeaveValuation.NoLeavePolicy, (decimal?)null), (noPolicy.Status, noPolicy.ReasonKey, noPolicy.Amount));

        var noPay = LeaveValuation.Value(Frozen(null, SettlementCalculation.NoRule, [Payout(13m, 10m)], null), []);
        Assert.Equal((LeaveEmployeeValue.CannotValue, (decimal?)null), (noPay.Status, noPay.Amount));

        var noLeaveRule = LeaveValuation.Value(Frozen(Rule(null), null, [Payout(13m, 10m)], Guid.NewGuid()), []);
        Assert.Equal((LeaveEmployeeValue.CannotValue, SettlementCalculation.LeaveRuleMissing), (noLeaveRule.Status, noLeaveRule.ReasonKey));

        var noWage = LeaveValuation.Value(Frozen(Rule("$wage / 30 * $units", "test_other"), null, [Payout(13m, 10m)], Guid.NewGuid()), []);
        Assert.Equal((LeaveEmployeeValue.CannotValue, SettlementCalculation.NoWage), (noWage.Status, noWage.ReasonKey));
    }

    [Fact]
    public void FR_HRM_LVE_10_totals_are_by_currency_and_count_only_valued_people()
    {
        var values = new[]
        {
            new LeaveEmployeeValue(LeaveEmployeeValue.Valued, 100m, "AAA", null, []),
            new LeaveEmployeeValue(LeaveEmployeeValue.Valued, 50m, "AAA", null, []),
            new LeaveEmployeeValue(LeaveEmployeeValue.Valued, 7m, "BBB", null, []),
            new LeaveEmployeeValue(LeaveEmployeeValue.CannotValue, null, "AAA", "x", []),
        };
        Assert.Equal([("AAA", 150m), ("BBB", 7m)], LeaveValuation.TotalsByCurrency(values));
    }

    private static readonly DateOnly YearEnd = new(2026, 12, 31);

    private static LeaverEntry Entry(decimal quantity, string kind = "opening", int year = 2026, DateOnly? date = null, bool yearEnd = false) => new(year, date ?? new DateOnly(2026, 1, 1), kind, quantity, yearEnd);

    private static readonly HashSet<int> Closed = [2025];

    private static List<LeavePayout> Leaver(LeaveTypeRules? rules, params LeaverEntry[] entries) => [.. LeaverLeave.Payouts(Type, "TA", "day", rules, 2026, YearEnd, entries, Closed)];

    /// <summary>TEST ONLY: 15 days, at most 10 paid out, 4 carried, 1 lapsed by the year end. The leaver's units never depend on the year end; where and how much is entered does.</summary>
    [Fact]
    public void FR_HRM_PAY_26_FR_HRM_LVE_11_S183b_a_leaver_is_paid_the_same_units_whether_or_not_the_year_end_closed_the_year()
    {
        var before = Assert.Single(Leaver(Rules(true, 10m), Entry(20m), Entry(-5m, "usage")));
        Assert.Equal((15m, 10m, 2026, 10m), (before.Balance, before.Units, before.LedgerYear, before.LedgerUnits));

        LeaverEntry[] closed =
        [
            Entry(20m), Entry(-5m, "usage"), Entry(-10m, "encashment", date: YearEnd, yearEnd: true), Entry(-4m, "carry_forward", date: YearEnd, yearEnd: true), Entry(-1m, "lapse", date: YearEnd, yearEnd: true),
            Entry(4m, "carry_forward", 2027, YearEnd.AddDays(1)),
        ];
        var after = Assert.Single(Leaver(Rules(true, 10m), closed));
        Assert.Equal((15m, 10m, 2027, 0m), (after.Balance, after.Units, after.LedgerYear, after.LedgerUnits)); // the year end's own payout holds the ten days already

        // The year end carried what the leaver is paid: the days are taken out of the year that holds them.
        var carried = Assert.Single(Leaver(Rules(true, 10m), Entry(6m), Entry(-6m, "carry_forward", date: YearEnd, yearEnd: true), Entry(6m, "carry_forward", 2027, YearEnd.AddDays(1))));
        Assert.Equal((6m, 6m, 2027, 6m), (carried.Balance, carried.Units, carried.LedgerYear, carried.LedgerUnits));
    }

    [Fact]
    public void FR_HRM_PAY_26_FR_HRM_LVE_11_S183b_a_payout_of_an_earlier_year_end_that_no_pay_run_reaches_is_the_settlements_and_is_not_entered_again()
    {
        var payouts = Leaver(Rules(true, 10m), Entry(-3m, "encashment", 2025, YearEnd, true), Entry(5m));
        Assert.Equal([(2025, 3m, 0m), (2026, 5m, 5m)], payouts.Select(p => (p.LeaveYear, p.Units, p.LedgerUnits)));
        Assert.Equal([(2026, 5m)], Leaver(Rules(true, 10m), Entry(-3m, "encashment", 2025, new DateOnly(2025, 12, 31), true), Entry(5m)).Select(p => (p.LeaveYear, p.Units))); // dated in time: a pay run paid it
    }

    [Fact]
    public void FR_HRM_CMP_07_S183b_only_a_policy_says_that_nothing_is_owed()
    {
        Assert.Equal((0m, false), (Assert.Single(Leaver(Rules(false), Entry(5m))).Units, Assert.Single(Leaver(Rules(false), Entry(5m))).Undecided)); // lapses by the policy
        Assert.Equal((0m, true), (Assert.Single(Leaver(null, Entry(5m))).Units, Assert.Single(Leaver(null, Entry(5m))).Undecided));
        Assert.False(Assert.Single(Leaver(null, Entry(5m), Entry(-5m, "usage"))).Undecided); // nothing left: nothing to decide
        Assert.Empty(Leaver(Rules(true, 10m), Entry(5m, date: YearEnd.AddDays(1)))); // granted after the last working day
    }

    /// <summary>Re-check of S1.83b, M3: days of an earlier leave year wait for its year end; what a confirmed year end left behind no policy decided on.</summary>
    [Fact]
    public void FR_HRM_PAY_26_FR_HRM_LVE_11_S183b_days_of_an_earlier_leave_year_wait_for_its_year_end_and_nothing_is_paid_or_settled_before()
    {
        LeaverEntry[] open = [Entry(15m, year: 2024, date: new DateOnly(2024, 6, 1)), Entry(5m)];
        var payouts = Leaver(Rules(true, 10m), open);
        Assert.Equal([(2024, 15m, 0m, true, false), (2026, 5m, 5m, false, false)], payouts.Select(p => (p.LeaveYear, p.Balance, p.Units, p.WaitsForYearEnd, p.Undecided)));
        var line = SettlementCalculation.LeaveEncashment(Frozen(Rule("$wage / 30 * $units"), null, payouts, Guid.NewGuid()));
        Assert.Equal(("incomplete", SettlementCalculation.LeaveWaitsForYearEnd, (decimal?)null), (line.Status, line.ReasonKey, line.Amount));

        var behind = Leaver(null, Entry(4m, year: 2025, date: new DateOnly(2025, 6, 1)));
        Assert.Equal([(2025, 4m, 0m, false, true)], behind.Select(p => (p.LeaveYear, p.Balance, p.Units, p.WaitsForYearEnd, p.Undecided)));
        Assert.Empty(Leaver(Rules(true, 10m), Entry(4m, year: 2024, date: new DateOnly(2024, 6, 1)), Entry(-4m, "usage", 2024, new DateOnly(2024, 7, 1)))); // nothing left: nothing to wait for
    }
}
