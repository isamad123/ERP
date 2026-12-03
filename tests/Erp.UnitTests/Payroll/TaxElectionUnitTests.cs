using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Slice S1.54 part d, gaps G11 and G12 (CR-126 S1.54d detail c, d; FR-HRM-PAY-17, -18, -21) as pure rules: elections (arrears of earlier years at those years' slabs, a
/// loss-of-employment payment at the average rate of earlier years) and the taxpayer class (the slab table chosen by the recorded class).
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law (AS-4). The S1.36a TEST slab: nothing up to
/// 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess. The TEST slab of an earlier year: nothing up to 500,000, then 10% of the excess.</para>
/// </summary>
public sealed class TaxElectionUnitTests
{
    private static readonly DateOnly From = new(2027, 7, 1);

    private static readonly SnapshotTable TestSlab = new("test.slab", Guid.CreateVersion7(), From, "slab",
    [
        new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 600_000m, 1_200_000m, 0m, 0.05m, null),
        new SnapshotTableRow(3, 1_200_000m, null, 30_000m, 0.15m, null),
    ]);

    private static readonly SnapshotTable EarlierSlab = new("test.slab", Guid.CreateVersion7(), new DateOnly(2025, 7, 1), "slab",
    [
        new SnapshotTableRow(1, 0m, 500_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 500_000m, null, 0m, 0.10m, null),
    ]);

    private static readonly SnapshotTable OtherSlab = new("test.slab_other", Guid.CreateVersion7(), From, "slab", [new SnapshotTableRow(1, 0m, null, 0m, 0.10m, null)]);

    private static readonly TaxpayerClassRule ClassTest = new(["test_other_income"], "test_salaried", "test_other", "test.class_share", TaxElections.Above,
        [new TaxClassSlab("test_salaried", "test.slab"), new TaxClassSlab("test_other", "test.slab_other")]);

    private static TaxRule Rule(TaxElectionsRule? elections = null, TaxpayerClassRule? classTest = null) =>
        new(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], [], [], TaxProjection.RemainingMonthsEqual, [], new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            new TaxIrregularRule([new TaxIrregularKind("test_golden", TaxIrregular.InMonth, null)], new TaxIrregularTreatment(TaxIrregular.InMonth, null)))
        { Elections = elections, TaxpayerClass = classTest };

    private static StatutoryLine Line(string code, decimal amount, string? kind = null, DateOnly? periodStart = null) =>
        new(Guid.CreateVersion7(), code, "earning", amount, new Dictionary<string, bool> { ["taxable"] = true }, kind, periodStart);

    private static TaxFrozen Frozen(TaxRule rule, IReadOnlyList<TaxElectionFrozen>? elections = null, TaxClassFrozen? cls = null) =>
        new TaxFrozen(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 12, 0, null, [], 0m, 0m, [], [TestSlab, OtherSlab]) { Elections = elections, Class = cls };

    [Fact]
    public void FR_HRM_PAY_18_G11_arrears_of_an_earlier_year_are_taxed_at_that_years_slabs_only_with_a_verified_election()
    {
        // Month 1 of TEST tax year 2027: basic 100,000 and arrears 60,000 relating to March 2026 (tax year 2025, July start). Slab income: 100,000 + 11 x 100,000 =
        // 1,200,000: 5% x 600,000 = 30,000, 2,500 this month. The election: tax year 2025's recorded income 1,000,000 on that year's TEST slab: 10% x 500,000 = 50,000;
        // with the arrears 1,060,000: 56,000; the arrears take 6,000 whole. Total 8,500.
        var arrears = new DateOnly(2026, 3, 1);
        var election = new TaxElectionFrozen(Guid.CreateVersion7(), TaxElections.ArrearsEarlierYears, [new TaxElectionYearFrozen(2025, 1_000_000m, null, EarlierSlab)]);
        var rule = Rule(new TaxElectionsRule(new TaxArrearsElectionRule(), null));
        var lines = new[] { Line("BASIC", 100_000m), Line("ARREARS", 60_000m, null, arrears) };
        var elected = TaxCalculation.Calculate(Frozen(rule, [election]), lines, From);
        Assert.True(elected.Problem is null, string.Join("\n", elected.Steps));
        Assert.Equal(8_500m, elected.Amount);
        Assert.Equal(60_000m, elected.Facts[TaxCalculation.SeparateTaxedIncome]);
        Assert.Equal(6_000m, elected.Facts[TaxCalculation.SeparateTax]);
        Assert.Contains(elected.Steps, s => s.Contains("arrears of tax year 2025 (ARREARS) 60000 at that year's slabs (test.slab from 2025-07-01): recorded 1000000; tax on 1060000 56000", StringComparison.Ordinal) && s.Contains("- tax on 1000000 50000", StringComparison.Ordinal));

        // No election (the default): the arrears are in the year's slab income as the rule's arrears treatment says (in the month): 1,260,000: 30,000 + 15% x 60,000
        // = 39,000, 3,250 this month.
        var plain = TaxCalculation.Calculate(Frozen(rule), lines, From);
        Assert.Equal(3_250m, plain.Amount);
        Assert.Equal(0m, plain.Facts[TaxCalculation.SeparateTax]);

        // An election whose year has no recorded figures, or no slab version for that year, stops the employee with the reason (never the current slabs silently).
        var missing = TaxCalculation.Calculate(Frozen(rule, [election with { Years = [new TaxElectionYearFrozen(2024, 1_000_000m, null, EarlierSlab)] }]), lines, From);
        Assert.Equal(TaxCalculation.ElectionYearMissing, missing.Problem);
        var noSlab = TaxCalculation.Calculate(Frozen(rule, [election with { Years = [new TaxElectionYearFrozen(2025, 1_000_000m, null, null)] }]), lines, From);
        Assert.Equal(TaxCalculation.ElectionYearMissing, noSlab.Problem);

        // A verified election the rule in force no longer offers stops the employee too.
        Assert.Equal(TaxCalculation.ElectionNotOffered, TaxCalculation.Calculate(Frozen(Rule(), [election]), lines, From).Problem);
    }

    [Fact]
    public void FR_HRM_PAY_18_G11_review_finding_1_a_second_batch_of_arrears_of_the_same_earlier_year_is_taxed_on_top_of_the_first()
    {
        // TEST ONLY. Tax year 2025's recorded income 450,000 on that year's TEST slab (nothing to 500,000, then 10%). Month 1 pays 40,000 of 2025 arrears: tax on
        // 490,000 minus tax on 450,000 = 0. Month 3 pays 40,000 more: the first batch is part of 2025's income below it, so tax on 530,000 (3,000) minus tax on 490,000
        // (0) = 3,000, not 0.
        var arrears = new DateOnly(2026, 3, 1);
        var election = new TaxElectionFrozen(Guid.CreateVersion7(), TaxElections.ArrearsEarlierYears, [new TaxElectionYearFrozen(2025, 450_000m, null, EarlierSlab)]);
        var rule = Rule(new TaxElectionsRule(new TaxArrearsElectionRule(), null));
        var first = TaxCalculation.Calculate(Frozen(rule, [election]), [Line("BASIC", 100_000m), Line("ARREARS", 40_000m, null, arrears)], From);
        Assert.True(first.Problem is null, string.Join("\n", first.Steps));
        Assert.Equal(0m, first.Facts[TaxCalculation.SeparateTax]);

        TaxYearToDateLine[] ytd =
        [
            new("earning", ["taxable"], 200_000m),
            new("earning", ["taxable"], 40_000m, null, EarlierYear: true, Arrears: true) { RelatesTo = 2025 },
        ];
        var month3 = new TaxFrozen(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 10, 2, null, ytd, 0m, 0m, [], [TestSlab, OtherSlab], SeparateIncomeEarlier: 40_000m)
        { Elections = [election] };
        var third = TaxCalculation.Calculate(month3, [Line("BASIC", 100_000m), Line("ARREARS", 40_000m, null, arrears)], From.AddMonths(2));
        Assert.True(third.Problem is null, string.Join("\n", third.Steps));
        Assert.Equal(3_000m, third.Facts[TaxCalculation.SeparateTax]);
        Assert.Contains(third.Steps, s => s.Contains("recorded 450000 + paid earlier this tax year 40000; tax on 530000 3000", StringComparison.Ordinal));

        // A batch of another earlier year is not counted under 2025.
        TaxYearToDateLine[] other = [ytd[0], ytd[1] with { RelatesTo = 2024 }];
        var elsewhere = TaxCalculation.Calculate(month3 with { YearToDate = other }, [Line("BASIC", 100_000m), Line("ARREARS", 40_000m, null, arrears)], From.AddMonths(2));
        Assert.Equal(0m, elsewhere.Facts[TaxCalculation.SeparateTax]);
    }

    [Fact]
    public void FR_HRM_PAY_18_FR_HRM_PAY_19_G11_review_finding_2_elected_arrears_of_a_partly_exempt_item_count_alike_in_the_month_paid_and_later()
    {
        // TEST ONLY. A rule with an exemption of the flag test_med up to a fixed TEST 30,000 a year. Month 1 pays basic 100,000 and 24,000 of elected 2025 arrears flagged
        // test_med; month 2 basic 100,000 only. The elected arrears are taxed at 2025's slabs, outside this year's income and outside this year's exemption, in both months:
        // the annual income stays 1,200,000.
        var arrears = new DateOnly(2026, 3, 1);
        var cap = new SnapshotTable("test.med_cap", Guid.CreateVersion7(), From, "ceiling", [new SnapshotTableRow(1, null, null, 30_000m, null, null)]);
        var election = new TaxElectionFrozen(Guid.CreateVersion7(), TaxElections.ArrearsEarlierYears, [new TaxElectionYearFrozen(2025, 450_000m, null, EarlierSlab)]);
        var rule = Rule(new TaxElectionsRule(new TaxArrearsElectionRule(), null)) with
        {
            Exemptions = [new TaxExemptionRule("test_med", "test_med", null, [new TaxLimit(TaxLimits.Fixed, "test.med_cap")])],
        };
        var med = new StatutoryLine(Guid.CreateVersion7(), "MED_ARREARS", "earning", 24_000m, new Dictionary<string, bool> { ["taxable"] = true, ["test_med"] = true }, null, arrears);
        TaxFrozen Month(int no, IReadOnlyList<TaxYearToDateLine> ytd, decimal separateEarlier) =>
            new(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 13 - no, no - 1, null, ytd, 0m, 0m, [], [TestSlab, cap], SeparateIncomeEarlier: separateEarlier) { Elections = [election] };

        var one = TaxCalculation.Calculate(Month(1, [], 0m), [Line("BASIC", 100_000m), med], From);
        Assert.True(one.Problem is null, string.Join("\n", one.Steps));
        TaxYearToDateLine[] ytd =
        [
            new("earning", ["taxable"], 100_000m),
            new("earning", ["taxable", "test_med"], 24_000m, null, EarlierYear: true, Arrears: true) { RelatesTo = 2025 },
        ];
        var two = TaxCalculation.Calculate(Month(2, ytd, 24_000m), [Line("BASIC", 100_000m)], From.AddMonths(1));
        Assert.True(two.Problem is null, string.Join("\n", two.Steps));
        Assert.Equal(1_200_000m, one.Breakdown!.AnnualIncome);
        Assert.Equal(one.Breakdown.AnnualIncome, two.Breakdown!.AnnualIncome);
    }

    [Fact]
    public void FR_HRM_PAY_18_G11_a_loss_of_employment_payment_is_taxed_at_the_average_rate_of_the_preceding_years()
    {
        // TEST ONLY: three preceding years: 100,000 on 1,000,000 (0.1), 300,000 on 2,000,000 (0.15), 150,000 on 1,500,000 (0.1). Mean of rates 0.35 / 3 = 0.1166666667;
        // on a golden handshake of 500,000: 58,333.3334 (four places). With basic 100,000 (2,500 a month as above): 60,833.3334, rounded to the rupee 60,833.
        var years = new List<TaxElectionYearFrozen>
        {
            new(2024, 1_000_000m, 100_000m, null),
            new(2025, 2_000_000m, 300_000m, null),
            new(2026, 1_500_000m, 150_000m, null),
        };
        var election = new TaxElectionFrozen(Guid.CreateVersion7(), TaxElections.LossOfEmployment, years);
        var mean = Rule(new TaxElectionsRule(null, new TaxLossElectionRule(["test_golden"], 3, TaxElections.MeanOfRates)));
        var lines = new[] { Line("BASIC", 100_000m), Line("GOLDEN", 500_000m, "test_golden") };
        var outcome = TaxCalculation.Calculate(Frozen(mean, [election]), lines, From);
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(60_833m, outcome.Amount);
        Assert.Equal(58_333.3334m, outcome.Facts[TaxCalculation.SeparateTax]);
        Assert.Equal(500_000m, outcome.Facts[TaxCalculation.SeparateTaxedIncome]);
        Assert.Contains(outcome.Steps, s => s.Contains("at the average rate of tax years 2024 to 2026 (mean_of_rates", StringComparison.Ordinal));

        // The rule's other method: 550,000 / 4,500,000 = 0.1222222222: 61,111.1111; with the basic share 63,611.
        var total = Rule(new TaxElectionsRule(null, new TaxLossElectionRule(["test_golden"], 3, TaxElections.TotalTaxOverIncome)));
        Assert.Equal(63_611m, TaxCalculation.Calculate(Frozen(total, [election]), lines, From).Amount);

        // An admin changes the number of years to 2 by a new rule version: the years 2025 and 2026 count: mean of 0.15 and 0.1 = 0.125: 62,500 + 2,500 = 65,000.
        var two = Rule(new TaxElectionsRule(null, new TaxLossElectionRule(["test_golden"], 2, TaxElections.MeanOfRates)));
        Assert.Equal(65_000m, TaxCalculation.Calculate(Frozen(two, [election]), lines, From).Amount);

        // A preceding year without its tax stops the employee.
        var gap = election with { Years = [years[0], years[1]] };
        Assert.Equal(TaxCalculation.ElectionYearMissing, TaxCalculation.Calculate(Frozen(mean, [gap]), lines, From).Problem);

        // Without the election the payment is ordinary slab income (the rule's treatment, in the month): 1,700,000: 30,000 + 15% x 500,000 = 105,000, 8,750.
        Assert.Equal(8_750m, TaxCalculation.Calculate(Frozen(mean), lines, From).Amount);
    }

    [Fact]
    public void FR_HRM_PAY_17_G12_the_slab_table_follows_the_recorded_taxpayer_class_and_a_missing_class_stops_the_employee()
    {
        var rule = Rule(classTest: ClassTest);
        var lines = new[] { Line("BASIC", 100_000m) };

        // Salaried: the TEST slab, 2,500 a month. The other class: the other TEST slab (10% of everything): 120,000 a year, 10,000 a month.
        var salaried = TaxCalculation.Calculate(Frozen(rule, cls: new TaxClassFrozen(Guid.CreateVersion7(), "test_salaried", TaxElections.BasisYearStart)), lines, From);
        Assert.Equal(2_500m, salaried.Amount);
        Assert.Contains(salaried.Steps, s => s.StartsWith("taxpayer class test_salaried (record", StringComparison.Ordinal) && s.EndsWith("year_start): slab table test.slab", StringComparison.Ordinal));
        var other = TaxCalculation.Calculate(Frozen(rule, cls: new TaxClassFrozen(Guid.CreateVersion7(), "test_other", TaxElections.BasisDeclaration)), lines, From);
        Assert.Equal(10_000m, other.Amount);

        // No record: never a guessed class. A class the rule has no slab table for: stopped with the reason.
        Assert.Equal(TaxCalculation.ClassMissing, TaxCalculation.Calculate(Frozen(rule), lines, From).Problem);
        Assert.Equal(TaxCalculation.ClassNoTable, TaxCalculation.Calculate(Frozen(rule, cls: new TaxClassFrozen(Guid.CreateVersion7(), "test_unknown", TaxElections.BasisManual)), lines, From).Problem);

        // A rule without a class test ignores any record and keeps its one slab table.
        Assert.Equal(2_500m, TaxCalculation.Calculate(Frozen(Rule(), cls: new TaxClassFrozen(Guid.CreateVersion7(), "test_other", TaxElections.BasisManual)), lines, From).Amount);
    }

    [Fact]
    public void FR_HRM_PAY_17_G12_the_class_test_compares_the_salary_share_with_the_threshold()
    {
        // TEST threshold 0.75: 1,200,000 and 300,000 give 0.8 (salaried); 500,000 gives 0.7058823529 (other); exactly 0.75 is salaried only with at_least.
        Assert.Equal(("test_salaried", 0.8m), TaxElections.Classify(ClassTest, 1_200_000m, 300_000m, 0.75m));
        Assert.Equal(("test_other", 0.7058823529m), TaxElections.Classify(ClassTest, 1_200_000m, 500_000m, 0.75m));
        Assert.Equal("test_other", TaxElections.Classify(ClassTest, 900_000m, 300_000m, 0.75m).Class);
        Assert.Equal("test_salaried", TaxElections.Classify(ClassTest with { Comparison = TaxElections.AtLeast }, 900_000m, 300_000m, 0.75m).Class);
        Assert.Equal(("test_salaried", 1m), TaxElections.Classify(ClassTest, 0m, 0m, 0.75m));

        // An admin's new threshold table version (0.9) moves the first person to the other class.
        Assert.Equal("test_other", TaxElections.Classify(ClassTest, 1_200_000m, 300_000m, 0.9m).Class);
    }

    [Fact]
    public void FR_HRM_PAY_19_G11_the_years_an_election_needs_are_checked_against_the_rule()
    {
        var both = new TaxElectionsRule(new TaxArrearsElectionRule(), new TaxLossElectionRule(["test_golden"], 3, TaxElections.MeanOfRates));
        Assert.Null(TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [(2025, 1_000_000m, null)], both));
        Assert.Equal(("kind", TaxElections.NotOffered), TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [(2025, 1m, null)], both with { ArrearsOfEarlierYears = null }));
        Assert.Equal(("kind", TaxElections.NotOffered), TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [], null));
        Assert.Equal(("kind", TaxElections.KindInvalid), TaxElections.CheckYears("test_kind", 2027, [], both));
        Assert.Equal(("years", TaxElections.YearsMissing), TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [], both));
        Assert.Equal(("years[0].taxYear", TaxElections.YearNotEarlier), TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [(2027, 1m, null)], both));
        Assert.Equal(("years[1].taxYear", TaxElections.YearRepeated), TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [(2025, 1m, null), (2025, 2m, null)], both));
        Assert.Equal(("years[0].taxableIncome", TaxElections.AmountInvalid), TaxElections.CheckYears(TaxElections.ArrearsEarlierYears, 2027, [(2025, -1m, null)], both));
        Assert.Equal(("years[0].tax", TaxElections.TaxRequired), TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [(2024, 1m, null)], both));
        Assert.Equal(("years", TaxElections.YearsMissing), TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [(2024, 1m, 0m), (2025, 1m, 0m)], both));
        Assert.Equal(("years", TaxElections.YearsMissing), TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [(2023, 1m, 0m), (2025, 1m, 0m), (2026, 1m, 0m)], both));
        Assert.Null(TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [(2024, 1m, 0m), (2025, 1m, 0m), (2026, 1m, 0m)], both));
        Assert.Equal(("years[0].tax", TaxElections.AmountInvalid), TaxElections.CheckYears(TaxElections.LossOfEmployment, 2027, [(2024, 1m, 0.00001m)], both));
    }

    [Fact]
    public void FR_HRM_POL_04_G11_G12_the_new_parameters_are_optional_checked_beyond_the_schema_and_keep_an_old_rule_and_snapshot_unchanged()
    {
        using var bad = JsonDocument.Parse("""
            {"credits": [{"kind": "test_donation", "effect": "reduce_tax"}],
             "irregularPayments": {"kinds": [{"kind": "test_golden", "treatment": "in_month"}], "arrearsOfEarlierYear": {"treatment": "in_month"}},
             "elections": {"lossOfEmployment": {"kinds": ["test_golden", "test_unknown", "test_golden"], "precedingYears": 3, "method": "mean_of_rates"}},
             "taxpayerClass": {"otherIncomeKinds": ["test_donation"], "salariedClass": "a", "otherClass": "a", "thresholdTable": "t", "comparison": "above",
                               "slabTables": [{"class": "b", "table": "x"}, {"class": "b", "table": "y"}]}}
            """);
        var errors = TaxRulePolicy.Check(bad.RootElement);
        Assert.Equal([TaxElections.ElectionKindUnknown], errors["elections.lossOfEmployment.kinds[1]"]);
        Assert.Equal([TaxElections.ElectionKindRepeated], errors["elections.lossOfEmployment.kinds[2]"]);
        Assert.Equal([TaxElections.ClassRepeated], errors["taxpayerClass.slabTables[1].class"]);
        Assert.Equal([TaxElections.ClassesSame], errors["taxpayerClass.otherClass"]);
        Assert.Equal([TaxElections.ClassSlabMissing], errors["taxpayerClass.salariedClass"]);
        Assert.Equal([TaxElections.OtherIncomeIsCredit], errors["taxpayerClass.otherIncomeKinds[0]"]);

        // Read back: both parts, and the table codes include each class's slab table and the threshold table.
        using var good = JsonDocument.Parse("""
            {"elections": {"arrearsOfEarlierYears": {}, "lossOfEmployment": {"kinds": ["test_golden"], "precedingYears": 3, "method": "total_tax_over_income"}},
             "taxpayerClass": {"otherIncomeKinds": ["test_other_income"], "salariedClass": "test_salaried", "otherClass": "test_other", "thresholdTable": "test.class_share", "comparison": "at_least",
                               "slabTables": [{"class": "test_salaried", "table": "test.slab"}, {"class": "test_other", "table": "test.slab_other"}]}}
            """);
        var elections = TaxElections.ReadElections(good.RootElement)!;
        Assert.NotNull(elections.ArrearsOfEarlierYears);
        Assert.Equal(new TaxLossElectionRule(["test_golden"], 3, TaxElections.TotalTaxOverIncome) with { Kinds = elections.LossOfEmployment!.Kinds }, elections.LossOfEmployment);
        var cls = TaxElections.ReadClass(good.RootElement)!;
        Assert.Equal("test.slab_other", cls.SlabOf("test_other"));
        Assert.Contains("test.class_share", Rule(classTest: cls).TableCodes());
        Assert.Contains("test.slab_other", Rule(classTest: cls).TableCodes());

        // A rule and a snapshot without the new parts keep their stored form byte for byte (the engine version is unchanged, R-501): compared with the stored text of a
        // snapshot with a credit, an irregular kind, earlier-year arrears in the year to date and separate income (review S1.54d finding 9).
        var frozen = JsonSerializer.Serialize(Frozen(Rule()), PaySnapshotCodec.Options);
        Assert.DoesNotContain("lections", frozen, StringComparison.Ordinal);
        Assert.DoesNotContain("axpayerClass", frozen, StringComparison.Ordinal);
        Assert.DoesNotContain("\"class\"", frozen, StringComparison.OrdinalIgnoreCase);
        var slab = new SnapshotTable("test.slab", Guid.Parse("00000000-0000-7000-8000-0000000000a1"), From, "slab",
            [new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null), new SnapshotTableRow(2, 600_000m, null, 0m, 0.05m, null)]);
        var old = new TaxRule(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], [], [], TaxProjection.RemainingMonthsEqual, [new TaxCreditRule("test_zakat", "income", null)],
            new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            new TaxIrregularRule([new TaxIrregularKind("test_golden", TaxIrregular.InMonth, null)], new TaxIrregularTreatment(TaxIrregular.InMonth, null)));
        var stored = new TaxFrozen(null, null, Guid.Parse("00000000-0000-7000-8000-0000000000b1"), "test.tax_rule", old, 2027, 12, 10, 2, null,
            [new TaxYearToDateLine("earning", ["taxable"], 200_000m), new TaxYearToDateLine("earning", ["taxable"], 40_000m, null, true, true)], 0m, 0m,
            [new TaxCreditAmount("test_zakat", 1_000m)], [slab], 40_000m, 0m);
        Assert.Equal(
            @"{""problem"":null,""problemDetail"":null,""policyVersionId"":""00000000-0000-7000-8000-0000000000b1"",""policyCode"":""test.tax_rule"",""rule"":{""taxYearStartMonth"":7,""tableDate"":""tax_year_start"",""slabTable"":""test.slab"",""include"":[""taxable""],""subtract"":[],""exclude"":[],""projection"":""remaining_months_equal"",""credits"":[{""kind"":""test_zakat"",""effect"":""income"",""capTable"":null}],""surcharge"":{""method"":""none"",""rateTable"":null,""thresholdTable"":null,""base"":null},""minimumTaxTable"":null,""roundingUnit"":1,""roundingMode"":""half_up"",""refundsInMonth"":false,""refundAtTrueUp"":false,""irregular"":{""kinds"":[{""kind"":""test_golden"",""treatment"":""in_month"",""rateTable"":null}],""arrearsOfEarlierYear"":{""treatment"":""in_month"",""rateTable"":null}}},""taxYear"":2027,""periodsInYear"":12,""periodsLeft"":10,""periodsPaid"":2,""trueUp"":null,""yearToDate"":[{""kind"":""earning"",""flags"":[""taxable""],""amount"":200000,""irregularKind"":null,""earlierYear"":false,""arrears"":false},{""kind"":""earning"",""flags"":[""taxable""],""amount"":40000,""irregularKind"":null,""earlierYear"":true,""arrears"":true}],""previousIncome"":0,""previousTax"":0,""credits"":[{""kind"":""test_zakat"",""verified"":1000}],""tables"":[{""code"":""test.slab"",""tableId"":""00000000-0000-7000-8000-0000000000a1"",""validFrom"":""2027-07-01"",""kind"":""slab"",""rows"":[{""seq"":1,""lower"":0,""upper"":600000,""fixedAmount"":0,""rate"":0,""key"":null},{""seq"":2,""lower"":600000,""upper"":null,""fixedAmount"":0,""rate"":0.05,""key"":null}]}],""separateIncomeEarlier"":40000,""separateTaxEarlier"":0}",
            JsonSerializer.Serialize(stored, PaySnapshotCodec.Options));
    }

    [Fact]
    public void FR_HRM_PAY_17_G11_G12_every_new_key_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        Assert.All([.. TaxElections.ServiceKeys, .. TaxElections.CheckKeys, TaxCalculation.ElectionNotOffered, TaxCalculation.ElectionYearMissing, TaxCalculation.ClassMissing, TaxCalculation.ClassNoTable,
            .. TaxElectionPermissions.HandWritten.Select(p => "permissions." + p)], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
    }
}
