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
}
