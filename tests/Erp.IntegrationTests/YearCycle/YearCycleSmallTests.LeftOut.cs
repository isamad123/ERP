namespace Erp.IntegrationTests.YearCycle;

/// <summary>The claims beside the salary worked out by hand on paper (G29); no database.</summary>
public sealed partial class YearCycleSmallTests
{
    /// <summary>March pays 1,111.25 with the salary and 2,222.50 by its own run; January pays the person left out nothing at all, and February gives January's 1,900.40 once.</summary>
    [Fact]
    public void FR_KRN_QAS_01_FR_HRM_EXP_05_two_claims_of_a_month_and_the_claim_of_somebody_left_out_agree_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Full("s183"));
        Assert.Equal((1_111.25m, 2_222.50m), (Of(book, "TWO-CLAIMS", 2032, 3).Of(Parts.Claim), Of(book, "TWO-CLAIMS", 2032, 3, Runs.Expense).Net));
        Assert.DoesNotContain(book.Slips, s => s.Person == "LEFT-OUT" && s.Month == YearScript.Day(2032, 1, 1));
        var february = Of(book, "LEFT-OUT", 2032, 2);
        Assert.Equal((1_900.40m, 67_300m), (february.Of(Parts.Claim), february.Gross)); // 47,000, two fifths of it for the house, 1,500: the salary of one month
        Assert.Equal(0m, Of(book, "LEFT-OUT", 2032, 3).Of(Parts.Claim));
    }
}
