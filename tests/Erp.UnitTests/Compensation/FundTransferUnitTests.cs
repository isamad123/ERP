using Erp.Hrm.Application.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>S1.83f (FR-XM-30, R-2560 to R-2563): when a provident fund account goes along with a person to another company, and why it stays. Fictional codes.</summary>
public sealed class FundTransferUnitTests
{
    private static readonly FundTransferFacts Clear = new(ServiceKept: true, PayrollPaid: true, RequestWaiting: false, "AAA", SchemeThere: true, "AAA", null);

    [Fact]
    public void FR_XM_30_S183f_each_reason_alone_keeps_the_account_and_without_one_it_moves()
    {
        Assert.Equal(FundTransferStates.Due, FundTransferRules.Decide(Clear));
        Assert.Equal(FundTransferStates.WaitingPayroll, FundTransferRules.Decide(Clear with { PayrollPaid = false }));
        Assert.Equal(FundTransferStates.WaitingRequest, FundTransferRules.Decide(Clear with { RequestWaiting = true }));
        Assert.Equal(FundTransferStates.ServiceRestarted, FundTransferRules.Decide(Clear with { ServiceKept = false }));
        Assert.Equal(FundTransferStates.NoScheme, FundTransferRules.Decide(Clear with { SchemeThere = false }));
        Assert.Equal(FundTransferStates.OtherCurrency, FundTransferRules.Decide(Clear with { CurrencyThere = "BBB" }));
        Assert.Equal(FundTransferStates.AccountClosed, FundTransferRules.Decide(Clear with { TargetAccountStatus = "closed" }));
    }

    [Fact]
    public void FR_XM_30_S183f_an_account_there_is_enough_and_what_a_person_decides_is_said_before_what_ends_by_itself()
    {
        Assert.Equal(FundTransferStates.Due, FundTransferRules.Decide(Clear with { SchemeThere = false, TargetAccountStatus = "active" })); // HR opened it by hand
        Assert.Equal(FundTransferStates.NoScheme, FundTransferRules.Decide(Clear with { SchemeThere = false, PayrollPaid = false, RequestWaiting = true }));
        Assert.All(FundTransferStates.NeedPerson, s => Assert.DoesNotContain("waiting", s, StringComparison.Ordinal));
    }

    [Fact]
    public void FR_XM_30_S183f_both_entries_carry_a_day_no_earlier_than_the_move_the_last_entry_and_the_opening_there()
    {
        var first = new DateOnly(2032, 3, 1);
        Assert.Equal(first, FundTransferRules.DateOf(first, null, null));
        Assert.Equal(first, FundTransferRules.DateOf(first, first.AddDays(-1), first));
        Assert.Equal(first.AddDays(5), FundTransferRules.DateOf(first, first.AddDays(5), first.AddDays(2))); // the last month's contribution is dated on its payment day
        Assert.Equal(first.AddDays(9), FundTransferRules.DateOf(first, first.AddDays(5), first.AddDays(9)));
    }
}
