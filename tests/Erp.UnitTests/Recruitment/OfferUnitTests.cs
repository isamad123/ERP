using Erp.Hrm.Application.Recruitment;

namespace Erp.UnitTests.Recruitment;

/// <summary>The pure rules of offers and retention (slice S1.66c; FR-HRM-REC-10, -11, BR-12, FR-XM-05): moves, lines, the finance step, the retention date and the words of acceptance.</summary>
public sealed class OfferUnitTests
{
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("draft", "pending", true)]
    [InlineData("pending", "approved", true)]
    [InlineData("pending", "draft", true)]
    [InlineData("approved", "sent", true)]
    [InlineData("sent", "accepted", true)]
    [InlineData("sent", "superseded", true)]
    [InlineData("declined", "superseded", true)]
    [InlineData("expired", "superseded", true)]
    [InlineData("draft", "sent", false)]
    [InlineData("approved", "accepted", false)]
    [InlineData("accepted", "withdrawn", false)]
    [InlineData("accepted", "superseded", false)]
    [InlineData("withdrawn", "sent", false)]
    [InlineData("superseded", "draft", false)]
    public void FR_HRM_REC_10_FR_XM_05_an_offer_moves_only_forward_and_an_accepted_one_never_moves(string from, string to, bool allowed) =>
        Assert.Equal(allowed, OfferRules.CanMove(from, to));

    [Fact]
    public void FR_HRM_REC_10_an_offer_is_acceptable_only_while_sent_and_before_its_date()
    {
        Assert.True(OfferRules.Acceptable("sent", Now.AddMinutes(1), Now));
        Assert.False(OfferRules.Acceptable("sent", Now, Now)); // the moment of expiry is expired
        Assert.False(OfferRules.Acceptable("approved", Now.AddDays(1), Now));
        Assert.False(OfferRules.Acceptable("accepted", Now.AddDays(1), Now));
    }

    [Fact]
    public void FR_HRM_REC_10_lines_need_a_code_an_amount_above_zero_with_four_decimals_one_currency_and_no_repeat()
    {
        Assert.Empty(OfferRules.CheckLines([new("BASIC", 150000m, "TST", null), new("HOUSE", 0.0001m, "TST", "note")]));
        Assert.Contains("lines", OfferRules.CheckLines(null).Keys);
        Assert.Contains("lines", OfferRules.CheckLines([]).Keys);
        Assert.Contains("lines[0].amount", OfferRules.CheckLines([new("BASIC", 0m, "TST", null)]).Keys);
        Assert.Contains("lines[0].amount", OfferRules.CheckLines([new("BASIC", 1.00001m, "TST", null)]).Keys);
        Assert.Contains("lines[0].amount", OfferRules.CheckLines([new("BASIC", null, "TST", null)]).Keys);
        Assert.Contains("lines[0].currencyCode", OfferRules.CheckLines([new("BASIC", 1m, "tst", null)]).Keys);
        Assert.Contains("lines[1].componentCode", OfferRules.CheckLines([new("BASIC", 1m, "TST", null), new("basic", 1m, "TST", null)]).Keys);
        Assert.Contains("lines[0].componentCode", OfferRules.CheckLines([new(" BASIC", 1m, "TST", null)]).Keys);
        Assert.Contains("lines", OfferRules.CheckLines([new("A", 1m, "TST", null), new("B", 1m, "USD", null)]).Keys);
        Assert.Contains("lines", OfferRules.CheckLines([.. Enumerable.Range(0, OfferRules.MaxLines + 1).Select(i => new OfferLineWrite("C" + i, 1m, "TST", null))]).Keys);
    }

    [Theory]
    [InlineData(1000, 0, true)] // no threshold set: the safe reading, every offer goes to finance
    [InlineData(1000, 1000, true)] // at the threshold
    [InlineData(999.9999, 1000, false)]
    [InlineData(5000, 1000, true)]
    public void FR_HRM_REC_10_the_finance_step_applies_at_or_above_the_threshold_and_always_when_none_is_set(double total, double threshold, bool needed) =>
        Assert.Equal(needed, OfferRules.NeedsFinance((decimal)total, (decimal)threshold));

    [Fact]
    public void BR_12_retention_is_the_later_of_the_posting_close_and_the_application_end_plus_the_days_never_fewer_than_the_floor()
    {
        var closed = Now;
        Assert.Equal(closed.AddDays(30), OfferRules.RetentionDate(closed, null, 0)); // not set: the floor
        Assert.Equal(closed.AddDays(30), OfferRules.RetentionDate(closed, null, 10)); // a shorter setting never beats the floor
        Assert.Equal(closed.AddDays(180), OfferRules.RetentionDate(closed, null, 180));
        Assert.Equal(closed.AddDays(5 + 30), OfferRules.RetentionDate(closed, closed.AddDays(5), 0)); // an application that ended after the close counts from its end
        Assert.Equal(closed.AddDays(30), OfferRules.RetentionDate(closed, closed.AddDays(-5), 0));
    }

    [Theory]
    [InlineData("accept", true)]
    [InlineData("  Accept ", true)]
    [InlineData("I accept", true)]
    [InlineData("i   ACCEPT", true)]
    [InlineData("acceptt", false)]
    [InlineData("yes", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void FR_HRM_REC_10_the_typed_words_of_acceptance_ignore_case_and_spacing_only(string? typed, bool ok) => Assert.Equal(ok, OfferRules.AcceptWordsMatch(typed));

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("0123456789abcdef0123456789abcdeg", false)]
    [InlineData(null, false)]
    public void FR_HRM_REC_10_a_link_token_is_32_lower_case_hexadecimal_characters(string? token, bool ok) => Assert.Equal(ok, OfferRules.IsToken(token));
}
