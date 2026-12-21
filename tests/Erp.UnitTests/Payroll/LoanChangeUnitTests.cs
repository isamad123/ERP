using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>The pure plan of a loan change (slice S1.75c, FR-HRM-LON-04): what an approval replaces and makes, and what a loan policy offers.</summary>
public sealed class LoanChangeUnitTests
{
    private static OpenInstallment Row(int seq, decimal principal, decimal interest = 0m, string status = "scheduled", bool used = false) => new(Guid.NewGuid(), seq, principal, interest, status, used);

    private static LoanPolicyRules Rules(int? skips = null, bool restructure = false, bool early = false) =>
        new(null, [], null, "fixed_amount", 1000m, null, "none", 0m, 12, false, skips, restructure, early);

    [Fact]
    public void S175c_FR_HRM_LON_04_a_skip_moves_the_next_installments_with_their_own_amounts_and_the_principal_is_unchanged()
    {
        var open = new[] { Row(1, 3000m, 30m), Row(2, 3000m, 20m), Row(3, 3000m, 10m) };
        var plan = LoanChangeRules.Skip(open, 2);
        Assert.Null(plan.Problem);
        Assert.Equal([open[0].Id, open[1].Id], plan.Superseded);
        Assert.Equal([new NewInstallment(3000m, 30m), new NewInstallment(3000m, 20m)], plan.Created);
        Assert.Equal(open.Sum(i => i.Principal), open.Skip(2).Sum(i => i.Principal) + plan.Created.Sum(c => c.Principal));
        Assert.Equal(LoanChangeRules.SkipTooMany, LoanChangeRules.Skip(open, 4).Problem);
    }

    [Fact]
    public void S175c_FR_HRM_LON_04_early_settlement_makes_one_installment_of_the_rest_of_the_principal_without_interest()
    {
        var open = new[] { Row(2, 2500m, 25m), Row(3, 2500m, 25m) };
        var plan = LoanChangeRules.Settle(open);
        Assert.Equal(2, plan.Superseded.Count);
        Assert.Equal([new NewInstallment(5000m, 0m)], plan.Created);
    }

    [Fact]
    public void S175c_FR_HRM_LON_04_a_restructure_must_spread_exactly_the_remaining_principal()
    {
        var open = new[] { Row(1, 4000m), Row(2, 4000m) };
        var schedule = LoanSchedule.Build(LoanChangeRules.RemainingPrincipal(open), LoanMethods.None, 0m, 4, 12, 2, MidpointRounding.AwayFromZero);
        var plan = LoanChangeRules.Restructure(open, schedule);
        Assert.Null(plan.Problem);
        Assert.Equal(4, plan.Created.Count);
        Assert.Equal(8000m, plan.Created.Sum(c => c.Principal));
        Assert.NotNull(LoanChangeRules.Restructure(open, [new LoanInstallmentPlan(1, 100m, 0m)]).Problem);
    }

    [Fact]
    public void S175c_FR_HRM_LON_04_nothing_is_changed_while_a_run_holds_an_installment_or_hr_holds_one_or_nothing_is_left()
    {
        Assert.Equal(LoanChangeRules.RunOpen, LoanChangeRules.Settle([Row(1, 100m, used: true)]).Problem);
        Assert.Equal(LoanChangeRules.Held, LoanChangeRules.Skip([Row(1, 100m), Row(2, 100m, status: "held")], 1).Problem);
        Assert.Equal(LoanChangeRules.NothingLeft, LoanChangeRules.Settle([]).Problem);
    }

    [Fact]
    public void S175c_FR_HRM_LON_04_the_policy_decides_what_is_offered_and_unset_means_not_offered()
    {
        Assert.Equal(LoanChangeRules.NotOffered, LoanChangeRules.Offered(Rules(), LoanChangeKinds.Skip, 1, 0, null));
        Assert.Equal(LoanChangeRules.NotOffered, LoanChangeRules.Offered(Rules(), LoanChangeKinds.Restructure, null, 0, 3));
        Assert.Equal(LoanChangeRules.NotOffered, LoanChangeRules.Offered(Rules(), LoanChangeKinds.EarlySettlement, null, 0, null));
        Assert.Null(LoanChangeRules.Offered(Rules(skips: 2), LoanChangeKinds.Skip, 2, 0, null));
        Assert.Equal(LoanChangeRules.SkipTooMany, LoanChangeRules.Offered(Rules(skips: 2), LoanChangeKinds.Skip, 2, 1, null));
        Assert.Equal(LoanChangeRules.CountAbove, LoanChangeRules.Offered(Rules(restructure: true), LoanChangeKinds.Restructure, null, 0, 13));
        Assert.Null(LoanChangeRules.Offered(Rules(early: true), LoanChangeKinds.EarlySettlement, null, 0, null));
        Assert.Equal(LoanChangeRules.NotOffered, LoanChangeRules.Offered(Rules(early: true), "unknown", null, 0, null));
    }
}
