using Erp.Hrm.Application.Expenses;

namespace Erp.UnitTests.Expenses;

/// <summary>The matching of a corporate card transaction to a claim line (slice S1.75d, FR-HRM-EXP-08, R-2050): by reference, amount and date; on its own only when the pair is the only one both ways.</summary>
public sealed class CardMatchUnitTests
{
    private static readonly Guid Person = Guid.CreateVersion7();
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static CardClaimLine Line(string claimNo, decimal amount, DateOnly date, string currency = "PKR", Guid? person = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), claimNo, person ?? Person, date, amount, currency);

    private static CardTransaction Txn(decimal amount, DateOnly date, string? reference = null, Guid? person = null, string currency = "PKR") =>
        new(Guid.CreateVersion7(), person, date, amount, currency, reference);

    private static CardMatch? One(CardTransaction transaction, IReadOnlyList<CardClaimLine> lines, int days = 0, bool companyPays = false) => CardMatchRules.MatchAll([transaction], lines, days, companyPays).SingleOrDefault();

    [Fact]
    public void FR_HRM_EXP_08_one_line_with_the_same_amount_and_day_is_matched_by_amount_and_date()
    {
        var line = Line("EXP-1", 100m, Day);
        var match = One(Txn(100m, Day), [line, Line("EXP-2", 90m, Day)]);
        Assert.Equal(CardMatchRules.ByAmountDate, match?.Method);
        Assert.Equal(line.LineId, match?.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_two_lines_that_fit_are_left_for_a_person_to_choose()
    {
        var transaction = Txn(100m, Day);
        CardClaimLine[] lines = [Line("EXP-1", 100m, Day), Line("EXP-2", 100m, Day)];
        Assert.Null(One(transaction, lines));
        Assert.Equal(2, lines.Count(l => CardMatchRules.Fits(transaction, l))); // both are offered
    }

    [Fact]
    public void FR_HRM_EXP_08_the_claim_number_picks_the_line_when_the_dates_differ_and_other_lines_fit()
    {
        var wanted = Line("EXP-7", 100m, Day.AddDays(20));
        var match = One(Txn(100m, Day, " exp-7 "), [wanted, Line("EXP-8", 100m, Day)]);
        Assert.Equal(CardMatchRules.ByReference, match?.Method);
        Assert.Equal(wanted.LineId, match?.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_the_date_tolerance_is_the_settings_and_zero_means_the_same_day()
    {
        var line = Line("EXP-1", 100m, Day.AddDays(2));
        Assert.Null(One(Txn(100m, Day), [line], 0)?.ClaimLineId);
        Assert.Null(One(Txn(100m, Day), [line], 1)?.ClaimLineId);
        Assert.Equal(line.LineId, One(Txn(100m, Day), [line], 2)?.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_the_currency_the_cardholder_and_the_sign_must_agree()
    {
        var line = Line("EXP-1", 100m, Day, "USD");
        Assert.Null(One(Txn(100m, Day), [line], 0)?.ClaimLineId);
        Assert.Equal(line.LineId, One(Txn(100m, Day, currency: "usd"), [line], 0)?.ClaimLineId);
        Assert.Null(One(Txn(100m, Day, person: Guid.CreateVersion7(), currency: "USD"), [line], 0)?.ClaimLineId);
        Assert.Null(One(Txn(-100m, Day, currency: "USD"), [line], 0)?.ClaimLineId);
    }

    [Fact]
    public void FR_HRM_EXP_08_two_transactions_that_fit_one_line_are_left_for_a_person_because_a_match_can_stop_a_reimbursement()
    {
        var line = Line("EXP-1", 100m, Day);
        Assert.Empty(CardMatchRules.MatchAll([Txn(100m, Day), Txn(100m, Day)], [line], 0, false));
        // One of them names the claim: that one is matched and the other waits.
        var named = Txn(100m, Day, "EXP-1");
        Assert.Equal(new CardMatch(named.Id, line.LineId, CardMatchRules.ByReference), Assert.Single(CardMatchRules.MatchAll([Txn(100m, Day), named], [line], 0, false)));
    }

    [Fact]
    public void FR_HRM_EXP_08_a_transaction_that_names_a_claim_it_fits_twice_never_falls_through_to_another_claim()
    {
        CardClaimLine[] lines = [Line("EXP-1", 100m, Day.AddDays(3)), Line("EXP-1", 100m, Day.AddDays(4)), Line("EXP-2", 100m, Day)];
        Assert.Empty(CardMatchRules.MatchAll([Txn(100m, Day, "EXP-1")], lines, 0, false));
    }

    [Fact]
    public void FR_HRM_EXP_08_R_2130_on_a_statement_the_company_pays_amount_and_day_match_only_a_named_cardholder_on_one_statement()
    {
        var cash = Line("EXP-1", 500m, Day); // somebody paid 500 in cash that day
        Assert.Null(One(Txn(500m, Day), [cash], 0, companyPays: true)); // nobody is named: it may be another person's card
        Assert.NotNull(One(Txn(500m, Day), [cash], 0)); // the employee pays the card: a match changes no money
        Assert.Null(One(Txn(500m, Day, person: Guid.CreateVersion7()), [cash], 0, companyPays: true));
        Assert.Equal(cash.LineId, One(Txn(500m, Day, person: Person), [cash], 0, companyPays: true)?.ClaimLineId);
        Assert.Null(One(Txn(500m, Day, person: Person) with { OnAnotherStatement = true }, [cash], 0, companyPays: true)); // perhaps one purchase listed twice
        Assert.Equal(CardMatchRules.ByReference, One(Txn(500m, Day, "EXP-1"), [cash], 0, companyPays: true)?.Method); // the claim number says which claim
        Assert.Empty(CardMatchRules.MatchAll([Txn(500m, Day), Txn(500m, Day, person: Person)], [cash], 0, true)); // the unnamed one still makes it uncertain
    }
}
