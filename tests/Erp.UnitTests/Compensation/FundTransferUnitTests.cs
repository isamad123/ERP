using Erp.Hrm.Application.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>S1.83f (FR-XM-30, R-2560 to R-2563): when a provident fund account goes along with a person to another company, and why it stays. Fictional codes.</summary>
public sealed class FundTransferUnitTests
{
    private static readonly FundTransferFacts Clear = new(Empty: false, ServiceKept: true, PayrollPaid: true, SalarySettled: true, RequestWaiting: false, CurrencyCode: "AAA", SchemeThere: true, CurrencyThere: "AAA", TargetAccountStatus: null, MonthOpen: true);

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
        Assert.Equal(FundTransferStates.WaitingSalary, FundTransferRules.Decide(Clear with { SalarySettled = false }));
        Assert.Equal(FundTransferStates.NoPayGroup, FundTransferRules.Decide(Clear with { CurrencyThere = null })); // not known is not the same (R-2652)
        Assert.Equal(FundTransferStates.WaitingPeriod, FundTransferRules.Decide(Clear with { MonthOpen = false }));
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

    [Fact]
    public void FR_XM_30_S183f_an_empty_account_asks_nobody_and_only_waits_for_what_could_still_fill_it()
    {
        var empty = Clear with { Empty = true, ServiceKept = false, SchemeThere = false, CurrencyThere = null, TargetAccountStatus = "closed" };
        Assert.Equal(FundTransferStates.Due, FundTransferRules.Decide(empty)); // R-2654
        Assert.Equal(FundTransferStates.WaitingPayroll, FundTransferRules.Decide(empty with { PayrollPaid = false }));
        Assert.Equal(FundTransferStates.WaitingSalary, FundTransferRules.Decide(empty with { SalarySettled = false }));
    }

    [Fact]
    public void FR_XM_30_FR_XM_05_S183f_a_closed_month_of_either_company_takes_no_entry_and_the_first_day_open_in_both_does()
    {
        static FundMonth Month(int month, bool closed) => new(new DateOnly(2032, month, 1), new DateOnly(2032, month, 1).AddMonths(1).AddDays(-1), closed);
        var first = new DateOnly(2032, 3, 1);
        Assert.Equal(first, FundTransferRules.DateOf(first, null, null, [Month(3, false)], []));
        Assert.Equal(new DateOnly(2032, 4, 1), FundTransferRules.DateOf(first, null, null, [Month(3, true), Month(4, false)], [Month(3, false), Month(4, false)]));
        Assert.Equal(new DateOnly(2032, 6, 1), FundTransferRules.DateOf(first, null, null, [Month(3, true), Month(4, false), Month(5, true), Month(6, false)], [Month(3, false), Month(4, true), Month(5, false), Month(6, false)]));
        Assert.Null(FundTransferRules.DateOf(first, null, null, [Month(3, true)], [])); // the calendar ends: it waits
        Assert.Equal(new DateOnly(2032, 3, 20), FundTransferRules.DateOf(first, new DateOnly(2032, 3, 20), null, [Month(3, false)], [])); // an open month keeps the day
    }
}
