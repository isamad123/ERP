using Erp.Hrm.Application.Expenses;

namespace Erp.UnitTests.Expenses;

/// <summary>The matching of a corporate card transaction to a claim line (slice S1.75c, FR-HRM-EXP-08): by reference, amount and date; on its own only when exactly one line fits.</summary>
public sealed class CardMatchUnitTests
{
    private static readonly Guid Person = Guid.CreateVersion7();
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static CardClaimLine Line(string claimNo, decimal amount, DateOnly date, string currency = "PKR", Guid? person = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), claimNo, person ?? Person, date, amount, currency);

    private static CardTransaction Txn(decimal amount, DateOnly date, string? reference = null, Guid? person = null, string currency = "PKR") =>
        new(Guid.CreateVersion7(), person, date, amount, currency, reference);

    [Fact]
    public void FR_HRM_EXP_08_one_line_with_the_same_amount_and_day_is_matched_by_amount_and_date()
    {
        var line = Line("EXP-1", 100m, Day);
        var match = CardMatchRules.Match(Txn(100m, Day), [line, Line("EXP-2", 90m, Day)], 0);
        Assert.Equal(CardMatchRules.ByAmountDate, match.Method);
        Assert.Equal(line.LineId, match.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_two_lines_that_fit_are_left_for_a_person_to_choose()
    {
        var match = CardMatchRules.Match(Txn(100m, Day), [Line("EXP-1", 100m, Day), Line("EXP-2", 100m, Day)], 0);
        Assert.Null(match.Method);
        Assert.Null(match.ClaimLineId);
        Assert.Equal(2, match.Candidates.Count);
    }

    [Fact]
    public void FR_HRM_EXP_08_the_claim_number_picks_the_line_when_the_dates_differ_and_other_lines_fit()
    {
        var wanted = Line("EXP-7", 100m, Day.AddDays(20));
        var match = CardMatchRules.Match(Txn(100m, Day, " exp-7 "), [wanted, Line("EXP-8", 100m, Day)], 0);
        Assert.Equal(CardMatchRules.ByReference, match.Method);
        Assert.Equal(wanted.LineId, match.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_the_date_tolerance_is_the_settings_and_zero_means_the_same_day()
    {
        var line = Line("EXP-1", 100m, Day.AddDays(2));
        Assert.Null(CardMatchRules.Match(Txn(100m, Day), [line], 0).ClaimLineId);
        Assert.Null(CardMatchRules.Match(Txn(100m, Day), [line], 1).ClaimLineId);
        Assert.Equal(line.LineId, CardMatchRules.Match(Txn(100m, Day), [line], 2).ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_the_currency_the_cardholder_and_the_sign_must_agree()
    {
        var line = Line("EXP-1", 100m, Day, "USD");
        Assert.Null(CardMatchRules.Match(Txn(100m, Day), [line], 0).ClaimLineId);
        Assert.Equal(line.LineId, CardMatchRules.Match(Txn(100m, Day, currency: "usd"), [line], 0).ClaimLineId);
        Assert.Null(CardMatchRules.Match(Txn(100m, Day, person: Guid.CreateVersion7(), currency: "USD"), [line], 0).ClaimLineId);
        Assert.Null(CardMatchRules.Match(Txn(-100m, Day, currency: "USD"), [line], 0).ClaimLineId);
    }
}
