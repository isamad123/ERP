namespace Erp.IntegrationTests.YearCycle;

/// <summary>The medical claims of the book worked out by hand on paper (G8, CR-236); no database.</summary>
public sealed partial class YearCycleSmallTests
{
    /// <summary>10,000 a benefit year from July: 7,500.25 leave 2,499.75, so 4,000 are cut to that; the hospital plan has no limit; on 1 July the limit is whole again (R-3310, R-3312).</summary>
    [Fact]
    public void FR_KRN_QAS_01_FR_HRM_CMP_05_medical_claims_agree_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Full("s183"));
        Assert.Equal([7_500.25m, 2_499.75m, 6_000.10m], new[] { (2031, 9), (2032, 2), (2032, 7) }.Select(m => Of(book, "MEDICAL", m.Item1, m.Item2).Of(Parts.Medical)));
        Assert.Equal(3_300.30m, Of(book, "MEDICAL", 2032, 4, Runs.Expense).Net);

        // Money given back for a bill is no income: gross and tax are those of any other month.
        Assert.Equal(Of(book, "MEDICAL", 2031, 8).Gross, Of(book, "MEDICAL", 2031, 9).Gross);
        Assert.Equal(Of(book, "MEDICAL", 2031, 8).Of(Parts.Tax), Of(book, "MEDICAL", 2031, 9).Of(Parts.Tax));
        Assert.Equal(Of(book, "MEDICAL", 2031, 8).Net + 7_500.25m, Of(book, "MEDICAL", 2031, 9).Net);
    }
}
