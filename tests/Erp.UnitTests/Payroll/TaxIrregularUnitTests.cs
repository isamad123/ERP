using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Irregular payments of slice S1.36b (Build item 7, ruling Q5; FR-HRM-PAY-18): each treatment of the closed list worked by hand over a whole tax year, arrears
/// of this and of an earlier tax year, kinds the rule does not name, and the rule's check.
/// <para><b>Every table, rule and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law, and no treatment here says how
/// any law taxes a bonus, arrears or any other payment (AS-4, R-002, R-235).</para>
/// </summary>
public sealed class TaxIrregularUnitTests
{
    // TEST ONLY, fictional: 0 up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess.
    private static readonly SnapshotTable TestSlab = new("test.slab", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "slab",
    [
        new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 600_000m, 1_200_000m, 0m, 0.05m, null),
        new SnapshotTableRow(3, 1_200_000m, null, 30_000m, 0.15m, null),
    ]);

    // TEST ONLY, fictional rate table: 10%.
    private static readonly SnapshotTable TestRate = new("test.irregular_rate", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "rate", [new SnapshotTableRow(1, null, null, null, 0.10m, null)]);

    private static readonly Dictionary<string, bool> Taxable = new() { ["taxable"] = true };

    private static readonly DateOnly YearStart = new(2027, 7, 1);

    private static readonly string[] TaxableFlag = ["taxable"];

    private static readonly string[] AllTreatments = ["regular", "in_month", "averaged", "separate_rate", "exempt"];

    private static TaxRule Rule(string bonusTreatment, string projection = TaxProjection.RemainingMonthsEqual, string arrears = TaxIrregular.InMonth, bool irregular = true) =>
        new(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], [], [], projection, [], new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            irregular
                ? new TaxIrregularRule(
                    [new TaxIrregularKind("test_bonus", bonusTreatment, bonusTreatment == TaxIrregular.SeparateRate ? "test.irregular_rate" : null), new TaxIrregularKind("test_regular", TaxIrregular.Regular, null)],
                    new TaxIrregularTreatment(arrears, arrears == TaxIrregular.SeparateRate ? "test.irregular_rate" : null))
                : null);

    [Theory]
    [InlineData("taxable", null, TaxIrregular.SeparateRate, true)] // ordinary pay: taxed with the month
    [InlineData("taxable", "test_bonus", TaxIrregular.InMonth, true)]
    [InlineData("taxable", "test_bonus", TaxIrregular.SeparateRate, false)] // stands alone
    [InlineData("taxable", "test_bonus", TaxIrregular.Exempt, false)]
    [InlineData("taxable", "test_unknown", TaxIrregular.Exempt, true)] // the rule does not say
    [InlineData("test_other", null, TaxIrregular.InMonth, false)] // enters no base
    public void FR_HRM_CMP_05_R3544_a_component_taxed_with_the_month_is_known_before_a_run_that_pays_no_month(string flag, string? kind, string treatment, bool needs) =>
        Assert.Equal(needs, TaxRulePolicy.NeedsTheMonth(Rule(treatment), [flag], kind));

    private static StatutoryLine Line(string code, decimal amount, string? kind = null, DateOnly? periodStart = null) =>
        new(Guid.CreateVersion7(), code, "earning", amount, Taxable, kind, periodStart);

    /// <summary>
    /// Runs a tax year of twelve periods: 100,000 a month and the extra lines of each month; earlier months become the year to date with their irregular kind,
    /// and the separate-rate income and tax each month reports (as the result row keeps them). Returns each month's tax.
    /// </summary>
    private static List<decimal> Year(TaxRule rule, Func<int, IReadOnlyList<StatutoryLine>> extra)
    {
        var taxes = new List<decimal>();
        var ytd = new List<TaxYearToDateLine>();
        decimal sepIncome = 0m, sepTax = 0m, taxTaken = 0m;
        for (var month = 1; month <= 12; month++)
        {
            var start = YearStart.AddMonths(month - 1);
            IReadOnlyList<StatutoryLine> lines = [Line("BASIC", 100_000m), .. extra(month)];
            var frozen = new TaxFrozen(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 13 - month, month - 1, month == 12 ? TaxFrozen.YearEnd : null,
                [.. ytd, new TaxYearToDateLine("deduction", ["income_tax", "statutory"], taxTaken)], 0m, 0m, [], [TestSlab, TestRate], sepIncome, sepTax);
            var outcome = TaxCalculation.Calculate(frozen, lines, start);
            Assert.True(outcome.Problem is null, outcome.Problem + "\n" + string.Join("\n", outcome.Steps));
            taxes.Add(outcome.Amount!.Value);
            taxTaken += outcome.Amount!.Value;
            sepIncome += outcome.Facts[TaxCalculation.SeparateTaxedIncome];
            sepTax += outcome.Facts[TaxCalculation.SeparateTax];
            ytd.AddRange(lines.Select(l => new TaxYearToDateLine("earning", ["taxable"], l.Amount, l.TaxTreatment, l.PeriodStart is { } ps && ps < YearStart, l.PeriodStart is { } pa && pa < start)));
        }

        return taxes;
    }

    private static IReadOnlyList<StatutoryLine> BonusInMonthOne(int month) => month == 1 ? [Line("BONUS", 120_000m, "test_bonus")] : [];

    [Fact]
    public void FR_HRM_PAY_18_in_month_adds_the_bonus_to_the_years_income_without_projecting_it_and_spreads_its_tax_over_the_periods_left()
    {
        // By hand: month 1: 100,000 + 120,000 + 100,000 x 11 = 1,320,000: 30,000 + 15% x 120,000 = 48,000; / 12 = 4,000. Month 2: 220,000 earlier + 100,000
        // + 100,000 x 10 = 1,320,000: 48,000; (48,000 - 4,000) / 11 = 4,000. The year takes 48,000, the tax of the actual 1,320,000.
        var taxes = Year(Rule(TaxIrregular.InMonth), BonusInMonthOne);
        Assert.All(taxes, t => Assert.Equal(4_000m, t));
        Assert.Equal(48_000m, taxes.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_18_averaged_takes_the_extra_annual_tax_of_the_bonus_in_its_month_and_leaves_the_others_as_before()
    {
        // By hand: month 1 without the bonus 1,200,000: 30,000, with it 1,320,000: 48,000; 30,000 / 12 + 18,000 = 20,500. Month 2: 1,320,000: 48,000;
        // (48,000 - 20,500) / 11 = 2,500. The year takes 20,500 + 2,500 x 11 = 48,000.
        var taxes = Year(Rule(TaxIrregular.Averaged), BonusInMonthOne);
        Assert.Equal(20_500m, taxes[0]);
        Assert.All(taxes.Skip(1), t => Assert.Equal(2_500m, t));
        Assert.Equal(48_000m, taxes.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_18_separate_rate_taxes_the_bonus_by_its_own_table_and_keeps_it_out_of_the_slab_income_and_the_slab_deductions_later()
    {
        // By hand (TEST rate table 10%): month 1: 120,000 x 10% = 12,000 + the slab share 30,000 / 12 = 2,500: 14,500. Month 2: earlier slab income 100,000
        // (220,000 less the 120,000 taxed apart), slab tax deducted 2,500 (14,500 less 12,000): 1,200,000: 30,000; 27,500 / 11 = 2,500. Year: 30,000 + 12,000.
        var taxes = Year(Rule(TaxIrregular.SeparateRate), BonusInMonthOne);
        Assert.Equal(14_500m, taxes[0]);
        Assert.All(taxes.Skip(1), t => Assert.Equal(2_500m, t));
        Assert.Equal(42_000m, taxes.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_18_exempt_is_neither_taxed_nor_taxable_income()
    {
        var taxes = Year(Rule(TaxIrregular.Exempt), BonusInMonthOne);
        Assert.All(taxes, t => Assert.Equal(2_500m, t));
        var outcome = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.Exempt)), [Line("BASIC", 100_000m), Line("BONUS", 120_000m, "test_bonus")], YearStart);
        Assert.Equal(100_000m, outcome.Facts[TaxCalculation.TaxableIncomeYtd]);
        Assert.Equal(120_000m, outcome.Breakdown!.ThisPeriodExempt);
    }

    [Fact]
    public void FR_HRM_PAY_18_a_regular_kind_projects_like_pay_without_a_kind()
    {
        var withKind = Year(Rule(TaxIrregular.InMonth), _ => []);
        var regularKind = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth)), [Line("BASIC", 100_000m, "test_regular")], YearStart);
        Assert.Equal(withKind[0], regularKind.Amount);
    }

    [Fact]
    public void FR_HRM_PAY_18_an_irregular_payment_stays_out_of_the_average_of_annualise_current()
    {
        // By hand, annualise_current, in_month bonus of 120,000 in month 1. Month 2: average of regular pay (100,000 + 100,000) / 2 = 100,000, projected
        // 100,000 x 10; with the bonus in the average it would be 160,000. 220,000 + 100,000 + 1,000,000 = 1,320,000: 48,000; (48,000 - 4,000) / 11 = 4,000.
        var taxes = Year(Rule(TaxIrregular.InMonth, TaxProjection.AnnualiseCurrent), BonusInMonthOne);
        Assert.All(taxes, t => Assert.Equal(4_000m, t));
    }

    [Fact]
    public void FR_HRM_PAY_18_arrears_of_an_earlier_tax_year_follow_the_rules_arrears_treatment_and_arrears_of_this_year_are_not_projected()
    {
        // Arrears of 50,000 for a period of the previous tax year, the rule's arrears treatment separate_rate (TEST 10%): 5,000 apart, slab share 2,500.
        var earlierYear = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth, arrears: TaxIrregular.SeparateRate)),
            [Line("BASIC", 100_000m), Line("BASIC", 50_000m, periodStart: YearStart.AddMonths(-2))], YearStart);
        Assert.Equal(7_500m, earlierYear.Amount);
        Assert.Equal(50_000m, earlierYear.Facts[TaxCalculation.SeparateTaxedIncome]);

        // Arrears of this tax year (month 1's pay raised by 60,000, paid in month 3): in the year's income, not projected: 200,000 + 100,000 + 60,000
        // + 100,000 x 9 = 1,260,000: 30,000 + 15% x 60,000 = 39,000; (39,000 - 5,000) / 10 = 3,400.
        var frozen = new TaxFrozen(null, null, Guid.CreateVersion7(), "test.tax_rule", Rule(TaxIrregular.InMonth), 2027, 12, 10, 2, null,
            [new TaxYearToDateLine("earning", ["taxable"], 200_000m), new TaxYearToDateLine("deduction", ["income_tax", "statutory"], 5_000m)], 0m, 0m, [], [TestSlab, TestRate]);
        var thisYear = TaxCalculation.Calculate(frozen, [Line("BASIC", 100_000m), Line("BASIC", 60_000m, periodStart: YearStart)], YearStart.AddMonths(2));
        Assert.Equal(3_400m, thisYear.Amount);
        Assert.Equal(60_000m, thisYear.Breakdown!.ThisPeriodInMonth);
    }

    [Fact]
    public void FR_HRM_PAY_18_a_separate_rate_slab_table_is_read_once_at_the_total_of_the_periods_lines_so_splitting_a_payment_never_lowers_its_tax()
    {
        // Review S1.36b finding 1. The TEST slab as the separate table of test_bonus. One bonus of 1,200,000, or the same money as two components of 600,000:
        // the table at 1,200,000 = 5% x 600,000 = 30,000 either way (each half alone would be 0). Slab share of the salary: 1,200,000: 30,000 / 12 = 2,500.
        var rule = Rule(TaxIrregular.InMonth) with
        {
            Irregular = new TaxIrregularRule([new TaxIrregularKind("test_bonus", TaxIrregular.SeparateRate, "test.slab")], new TaxIrregularTreatment(TaxIrregular.InMonth, null)),
        };
        var whole = TaxCalculation.Calculate(Frozen(rule), [Line("BASIC", 100_000m), Line("BONUS", 1_200_000m, "test_bonus")], YearStart);
        var split = TaxCalculation.Calculate(Frozen(rule), [Line("BASIC", 100_000m), Line("BONUS_A", 600_000m, "test_bonus"), Line("BONUS_B", 600_000m, "test_bonus")], YearStart);
        Assert.Equal(32_500m, whole.Amount);
        Assert.Equal(whole.Amount, split.Amount);
        Assert.Equal(30_000m, split.Facts[TaxCalculation.SeparateTax]);
        Assert.Equal(1_200_000m, split.Facts[TaxCalculation.SeparateTaxedIncome]);
        Assert.Contains(split.Steps, s => s.Contains("BONUS_A + BONUS_B = 1200000", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_18_arrears_whose_treatment_is_regular_are_never_projected_and_stay_out_of_the_average_of_annualise_current()
    {
        // Review S1.36b finding 2. Arrears of 60,000 for a period of the previous tax year, the rule's arrears treatment regular: taken in the month, not projected:
        // 100,000 x 12 + 60,000 = 1,260,000: 30,000 + 15% x 60,000 = 39,000; / 12 = 3,250 (projected it would be 160,000 x 12: 11,500 or more).
        var earlierYear = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth, arrears: TaxIrregular.Regular)),
            [Line("BASIC", 100_000m), Line("BASIC", 60_000m, periodStart: YearStart.AddMonths(-2))], YearStart);
        Assert.Equal(3_250m, earlierYear.Amount);
        Assert.Equal(60_000m, earlierYear.Breakdown!.ThisPeriodInMonth);

        // annualise_current in month 3: the year to date holds 200,000 of pay and 60,000 of arrears (of month 1, paid in month 2). The average is of pay only:
        // (200,000 + 100,000) / 3 = 100,000, x 9 = 900,000; 260,000 + 100,000 + 900,000 = 1,260,000: 39,000; (39,000 - 5,000) / 10 = 3,400.
        var frozen = new TaxFrozen(null, null, Guid.CreateVersion7(), "test.tax_rule", Rule(TaxIrregular.InMonth, TaxProjection.AnnualiseCurrent), 2027, 12, 10, 2, null,
            [
                new TaxYearToDateLine("earning", TaxableFlag, 200_000m),
                new TaxYearToDateLine("earning", TaxableFlag, 60_000m, Arrears: true),
                new TaxYearToDateLine("deduction", ["income_tax", "statutory"], 5_000m),
            ], 0m, 0m, [], [TestSlab, TestRate]);
        Assert.Equal(3_400m, TaxCalculation.Calculate(frozen, [Line("BASIC", 100_000m)], YearStart.AddMonths(2)).Amount);
    }

    [Fact]
    public void FR_HRM_PAY_18_a_kind_the_rule_does_not_name_makes_the_employee_incomplete_never_regular()
    {
        var unmapped = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth)), [Line("BASIC", 100_000m), Line("GIFT", 10_000m, "test_gift")], YearStart);
        Assert.Null(unmapped.Amount);
        Assert.Equal(TaxCalculation.IrregularKindUnmapped, unmapped.Problem);
        var noRule = TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth, irregular: false)), [Line("BASIC", 100_000m), Line("BONUS", 10_000m, "test_bonus")], YearStart);
        Assert.Equal(TaxCalculation.IrregularNotDefined, noRule.Problem);

        // A line the base does not count needs no treatment; pay without a kind needs none either.
        var notTaxable = new StatutoryLine(Guid.CreateVersion7(), "MEAL", "earning", 5_000m, new Dictionary<string, bool>(), "test_gift");
        Assert.Null(TaxCalculation.Calculate(Frozen(Rule(TaxIrregular.InMonth, irregular: false)), [Line("BASIC", 100_000m), notTaxable], YearStart).Problem);
    }

    [Fact]
    public void FR_HRM_PAY_18_the_rule_checks_rate_tables_and_repeated_kinds_and_has_no_default()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new TaxRuleCheck()]);
        var type = catalog.Find(TaxRulePolicy.PolicyType)!;
        JsonElement P(object irregular) => JsonSerializer.SerializeToElement(new
        {
            taxYearStartMonth = 7, tableDate = "tax_year_start", slabTable = "test.slab", @base = new { include = TaxableFlag }, projection = "remaining_months_equal",
            credits = Array.Empty<object>(), surcharge = new { method = "none" }, minimumTax = new { method = "none" }, rounding = new { unit = 1, mode = "half_up" },
            refundsInMonth = false, refundAtTrueUp = false, irregularPayments = irregular,
        });
        var good = P(new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = "test.irregular_rate" } }, arrearsOfEarlierYear = new { treatment = "averaged" } });
        Assert.Empty(catalog.Check(type, good));
        var read = TaxRulePolicy.Read(good);
        Assert.Equal([new TaxIrregularKind("test_bonus", "separate_rate", "test.irregular_rate")], read.Irregular!.Kinds);
        Assert.Equal(new TaxIrregularTreatment("averaged", null), read.Irregular.ArrearsOfEarlierYear);
        Assert.Contains("test.irregular_rate", read.TableCodes());

        Assert.Contains(TaxRulePolicy.IrregularRateTableMissing,
            catalog.Check(type, P(new { kinds = new object[] { new { kind = "a", treatment = "separate_rate" } }, arrearsOfEarlierYear = new { treatment = "in_month" } }))["irregularPayments.kinds[0].rateTable"]);
        Assert.Contains(TaxRulePolicy.IrregularRateTableNotAllowed,
            catalog.Check(type, P(new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month", rateTable = "test.x" } }))["irregularPayments.arrearsOfEarlierYear.rateTable"]);
        Assert.Contains(TaxRulePolicy.IrregularKindRepeated,
            catalog.Check(type, P(new { kinds = new object[] { new { kind = "a", treatment = "exempt" }, new { kind = "a", treatment = "in_month" } }, arrearsOfEarlierYear = new { treatment = "in_month" } }))["irregularPayments.kinds[1].kind"]);
        Assert.NotEmpty(catalog.Check(type, P(new { kinds = new object[] { new { kind = "a", treatment = "some_law" } }, arrearsOfEarlierYear = new { treatment = "in_month" } })));
        Assert.NotEmpty(catalog.Check(type, P(new { kinds = Array.Empty<object>() })));
        Assert.Equal(AllTreatments, TaxIrregular.Treatments);
    }

    private static TaxFrozen Frozen(TaxRule rule) =>
        new(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 12, 0, null, [], 0m, 0m, [], [TestSlab, TestRate]);
}
