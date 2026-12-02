using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Slice S1.54 part c, gaps G2 and G3 (CR-126 S1.54c detail a to d; FR-HRM-PAY-17, -19, -21) as pure rules: partly exempt amounts (a component flag or an irregular kind
/// exempt up to the least of a fixed amount, a percentage of a named base and a percentage of the item, all read from tables) worked out over the tax year, and credit caps
/// by several limits with an income condition and a per-unit count from the declaration.
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law (AS-4). Worked by hand on the S1.36a TEST slab:
/// nothing up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess.</para>
/// </summary>
public sealed class TaxCapUnitTests
{
    private static readonly DateOnly From = new(2027, 7, 1);

    private static readonly string[] TestBasic = ["test_basic"];

    private static readonly string[] TaxableFlags = ["taxable"];

    private static readonly SnapshotTable TestSlab = new("test.slab", Guid.CreateVersion7(), From, "slab",
    [
        new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 600_000m, 1_200_000m, 0m, 0.05m, null),
        new SnapshotTableRow(3, 1_200_000m, null, 30_000m, 0.15m, null),
    ]);

    private static SnapshotTable Ceiling(string code, decimal amount) => new(code, Guid.CreateVersion7(), From, "ceiling", [new SnapshotTableRow(1, null, null, amount, null, null)]);

    private static SnapshotTable Rate(string code, decimal rate) => new(code, Guid.CreateVersion7(), From, "rate", [new SnapshotTableRow(1, null, null, null, rate, null)]);

    private static TaxRule Rule(IReadOnlyList<TaxExemptionRule>? exemptions = null, IReadOnlyList<TaxCreditRule>? credits = null) =>
        new(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], [], [], TaxProjection.RemainingMonthsEqual, credits ?? [], new TaxSurchargeRule("none", null, null, null), null, 1m, "half_up", false, false,
            new TaxIrregularRule([new TaxIrregularKind("test_gratuity", TaxIrregular.InMonth, null), new TaxIrregularKind("test_bonus", TaxIrregular.SeparateRate, "test.bonus_rate")], new TaxIrregularTreatment(TaxIrregular.InMonth, null)))
        { Exemptions = exemptions };

    private static StatutoryLine Line(string code, decimal amount, string? kind = null, params string[] flags) =>
        new(Guid.CreateVersion7(), code, "earning", amount, flags.Append("taxable").ToDictionary(f => f, _ => true), kind);

    private static TaxFrozen Frozen(TaxRule rule, int periodNo, IReadOnlyList<TaxYearToDateLine> ytd, IReadOnlyList<SnapshotTable> tables, IReadOnlyList<TaxCreditAmount>? credits = null) =>
        new(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 13 - periodNo, periodNo - 1, periodNo == 12 ? TaxFrozen.YearEnd : null, ytd, 0m, 0m, credits ?? [], [TestSlab, .. tables]);

    /// <summary>A tax year month by month with the same lines each month; the year to date is rebuilt from the earlier months' lines as the calculator's freeze does.</summary>
    private static List<TaxOutcome> Year(TaxRule rule, IReadOnlyList<SnapshotTable> tables, Func<int, IReadOnlyList<StatutoryLine>> lines, IReadOnlyList<TaxCreditAmount>? credits = null)
    {
        var outcomes = new List<TaxOutcome>();
        var paid = new List<StatutoryLine>();
        decimal tax = 0m;
        for (var month = 1; month <= 12; month++)
        {
            IReadOnlyList<TaxYearToDateLine> ytd =
            [
                .. paid.GroupBy(l => (string.Join(',', l.Flags.Keys.Order(StringComparer.Ordinal)), l.TaxTreatment))
                    .Select(g => new TaxYearToDateLine("earning", [.. g.First().Flags.Keys.Order(StringComparer.Ordinal)], g.Sum(l => l.Amount), g.Key.TaxTreatment)),
                new TaxYearToDateLine("deduction", ["income_tax", "statutory"], tax),
            ];
            var outcome = TaxCalculation.Calculate(Frozen(rule, month, ytd, tables, credits), lines(month), From.AddMonths(month - 1));
            Assert.True(outcome.Problem is null, outcome.Problem + "\n" + string.Join("\n", outcome.Steps));
            outcomes.Add(outcome);
            paid.AddRange(lines(month));
            tax += outcome.Amount!.Value;
        }

        return outcomes;
    }

    [Fact]
    public void FR_HRM_PAY_17_G2_a_percentage_of_a_named_base_exempts_part_of_an_allowance_over_the_year()
    {
        // TEST ONLY: medical allowance exempt up to 10% of basic (test.medical_rate). Basic 90,000 and medical 15,000 a month: for the year basic 1,080,000, medical
        // 180,000, exempt the least of 180,000 and 10% x 1,080,000 = 108,000. Taxable 1,260,000 - 108,000 = 1,152,000: 5% x 552,000 = 27,600, 2,300 a month.
        var rule = Rule([new TaxExemptionRule("test_medical", "test_medical", null, [new TaxLimit(TaxLimits.PercentOfBase, "test.medical_rate") { Base = ["test_basic"] }])]);
        var year = Year(rule, [Rate("test.medical_rate", 0.10m)], _ => [Line("BASIC", 90_000m, null, "test_basic"), Line("MEDICAL", 15_000m, null, "test_medical")]);
        Assert.All(year, o => Assert.Equal(2_300m, o.Amount));
        Assert.Equal(27_600m, year.Sum(o => o.Amount!.Value));

        // The facts to date: month 1 105,000 less the exempt part to date (the least of 15,000 and 10% x 90,000 = 9,000): 96,000; the year 1,152,000.
        Assert.Equal(96_000m, year[0].Facts[TaxCalculation.TaxableIncomeYtd]);
        Assert.Equal(1_152_000m, year[^1].Facts[TaxCalculation.TaxableIncomeYtd]);
        Assert.Equal(108_000m, year[0].Breakdown!.ExemptByCap);
        Assert.Contains(year[0].Steps, s => s.StartsWith("exemption test_medical (flag test_medical): item to date 15000, for the year 180000", StringComparison.Ordinal));
        Assert.Contains(year[0].Steps, s => s.Contains("test.medical_rate (version", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_17_G2_the_lesser_of_a_fixed_amount_and_a_percentage_and_an_admins_new_table_version_changes_the_next_month()
    {
        // TEST ONLY: employer provident fund contribution 12,000 a month, exempt up to the lesser of test.pf_cap (100,000) and 10% (test.pf_rate) of salary (100,000 a
        // month). For the year: fund 144,000; 10% x 1,200,000 = 120,000; fixed 100,000: exempt 100,000. Taxable 1,344,000 - 100,000 = 1,244,000: 30,000 + 15% x 44,000
        // = 36,600, 3,050 a month.
        var rule = Rule([new TaxExemptionRule("test_pf", "test_employer_pf", null,
            [new TaxLimit(TaxLimits.Fixed, "test.pf_cap"), new TaxLimit(TaxLimits.PercentOfBase, "test.pf_rate") { Base = ["test_pf_salary"] }])]);
        IReadOnlyList<StatutoryLine> Lines(int _) => [Line("BASIC", 100_000m, null, "test_pf_salary"), Line("PF_EMPLOYER", 12_000m, null, "test_employer_pf")];
        var before = Year(rule, [Ceiling("test.pf_cap", 100_000m), Rate("test.pf_rate", 0.10m)], Lines);
        Assert.All(before, o => Assert.Equal(3_050m, o.Amount));

        // An admin raises the fixed cap by a new table version (150,000): the least is now 10% of salary, 120,000. Taxable 1,224,000: 30,000 + 15% x 24,000 = 33,600,
        // 2,800 a month: every month works the exemption out again from the tables frozen for it.
        var after = Year(rule, [Ceiling("test.pf_cap", 150_000m), Rate("test.pf_rate", 0.10m)], Lines);
        Assert.All(after, o => Assert.Equal(2_800m, o.Amount));
    }

    [Fact]
    public void FR_HRM_PAY_17_G2_an_irregular_kind_is_exempt_up_to_the_least_of_a_fixed_amount_and_a_share_of_itself_and_only_slab_income_counts()
    {
        // TEST ONLY: a gratuity of 100,000 (irregular kind test_gratuity, in the month) in the year's last month, exempt up to the least of test.grat_cap (75,000) and
        // 50% of itself (test.grat_share): 50,000. Eleven months of 100,000 took 2,500 each (27,500). Year end: 1,100,000 + 100,000 + 100,000 - 50,000 = 1,250,000:
        // 30,000 + 15% x 50,000 = 37,500; 37,500 - 27,500 = 10,000 (without the exemption 1,300,000: 45,000, 17,500).
        var rule = Rule([new TaxExemptionRule("test_gratuity", null, "test_gratuity", [new TaxLimit(TaxLimits.Fixed, "test.grat_cap"), new TaxLimit(TaxLimits.PercentOfItem, "test.grat_share")])]);
        IReadOnlyList<SnapshotTable> tables = [Ceiling("test.grat_cap", 75_000m), Rate("test.grat_share", 0.50m)];
        IReadOnlyList<TaxYearToDateLine> ytd = [new("earning", ["taxable"], 1_100_000m), new("deduction", ["income_tax", "statutory"], 27_500m)];
        var outcome = TaxCalculation.Calculate(Frozen(rule, 12, ytd, tables), [Line("BASIC", 100_000m), Line("GRATUITY", 100_000m, "test_gratuity")], new DateOnly(2028, 6, 1));
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(10_000m, outcome.Amount);
        Assert.Equal(1_250_000m, outcome.Facts[TaxCalculation.TaxableIncomeYtd]);
        var without = TaxCalculation.Calculate(Frozen(rule with { Exemptions = null }, 12, ytd, tables), [Line("BASIC", 100_000m), Line("GRATUITY", 100_000m, "test_gratuity")], new DateOnly(2028, 6, 1));
        Assert.Equal(17_500m, without.Amount);

        // A separate-rate line carrying the item's flag is never in the item (only slab income is exempted); an item nobody was paid reads no table, so a missing table
        // stops only the employee who has the item.
        var flagged = Rule([new TaxExemptionRule("test_flag", "test_flag", null, [new TaxLimit(TaxLimits.Fixed, "test.missing")])]);
        var separate = TaxCalculation.Calculate(Frozen(flagged, 1, [], [Rate("test.bonus_rate", 0.10m)]), [Line("BASIC", 100_000m), Line("BONUS", 10_000m, "test_bonus", "test_flag")], From);
        Assert.Null(separate.Problem);
        Assert.Equal(2_500m + 1_000m, separate.Amount);
        var missing = TaxCalculation.Calculate(Frozen(flagged, 1, [], []), [Line("BASIC", 100_000m), Line("X", 1_000m, null, "test_flag")], From);
        Assert.Equal(TaxCalculation.TableMissing, missing.Problem);
    }

    [Fact]
    public void FR_HRM_PAY_19_G3_a_credit_is_the_least_of_its_limits_per_child_and_only_below_an_income_limit()
    {
        // TEST ONLY education credit (reduces income): least of 5% of the fee claimed (test.edu_fee), 25% of income (test.edu_income), 60,000 per child (test.edu_child),
        // and only while the annual income is below 1,500,000 (test.edu_limit).
        var credit = new TaxCreditRule("test_education", TaxRulePolicy.ReduceIncome, null)
        {
            Limits = [new TaxLimit(TaxLimits.PercentOfClaim, "test.edu_fee"), new TaxLimit(TaxLimits.PercentOfIncome, "test.edu_income"), new TaxLimit(TaxLimits.PerUnit, "test.edu_child")],
            IncomeLimit = new TaxIncomeLimit("test.edu_limit", TaxIncomeLimit.Below),
        };
        IReadOnlyList<SnapshotTable> tables = [Rate("test.edu_fee", 0.05m), Rate("test.edu_income", 0.25m), Ceiling("test.edu_child", 60_000m), Ceiling("test.edu_limit", 1_500_000m)];
        TaxOutcome Month1(decimal salary, TaxCreditAmount claim, TaxCreditRule? rule = null) =>
            TaxCalculation.Calculate(Frozen(Rule(credits: [rule ?? credit]), 1, [], tables, [claim]), [Line("BASIC", salary)], From);

        // 100,000 a month, fee 2,000,000 for 2 children: limits 100,000, 300,000, 120,000: 100,000. 1,200,000 - 100,000 = 1,100,000: 25,000; month 1 25,000 / 12 = 2,083.
        var two = Month1(100_000m, new TaxCreditAmount("test_education", 2_000_000m) { Units = 2 });
        Assert.Equal(2_083m, two.Amount);
        Assert.Equal(100_000m, two.Breakdown!.CreditsAgainstIncome);
        Assert.Contains(two.Steps, s => s.Contains("per unit 60000 x 2 = 120000", StringComparison.Ordinal));

        // One child: 60,000 is the least: 1,140,000: 27,000; 2,250.
        Assert.Equal(2_250m, Month1(100_000m, new TaxCreditAmount("test_education", 2_000_000m) { Units = 1 }).Amount);

        // No count verified: the per-unit limit is zero, so the credit is nil (conservative, shown in the trace): 30,000 / 12 = 2,500.
        var none = Month1(100_000m, new TaxCreditAmount("test_education", 2_000_000m));
        Assert.Equal(2_500m, none.Amount);
        Assert.Contains(none.Steps, s => s.Contains("no count declared = 0", StringComparison.Ordinal));

        // 125,000 a month is exactly 1,500,000: not below the limit, so no credit: 30,000 + 15% x 300,000 = 75,000; 6,250. With "at most" it counts: 1,400,000: 60,000; 5,000.
        Assert.Equal(6_250m, Month1(125_000m, new TaxCreditAmount("test_education", 2_000_000m) { Units = 2 }).Amount);
        var atMost = new TaxCreditRule(credit.Kind, credit.Effect, null) { Limits = credit.Limits, IncomeLimit = new TaxIncomeLimit("test.edu_limit", TaxIncomeLimit.AtMost) };
        Assert.Equal(5_000m, Month1(125_000m, new TaxCreditAmount("test_education", 2_000_000m) { Units = 2 }, atMost).Amount);

        // An admin's new table version of the per-child amount (TEST 40,000) changes the next calculation: 80,000 is the least: 1,120,000: 26,000; 2,167.
        IReadOnlyList<SnapshotTable> raised = [.. tables.Where(t => t.Code != "test.edu_child"), Ceiling("test.edu_child", 40_000m)];
        var next = TaxCalculation.Calculate(Frozen(Rule(credits: [credit]), 1, [], raised, [new TaxCreditAmount("test_education", 2_000_000m) { Units = 2 }]), [Line("BASIC", 100_000m)], From);
        Assert.Equal(2_167m, next.Amount);
    }

    [Fact]
    public void FR_HRM_PAY_21_G2_G3_the_new_parameters_are_optional_checked_beyond_the_schema_and_keep_an_old_rule_unchanged()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new TaxRuleCheck()]);
        var type = catalog.Find(TaxRulePolicy.PolicyType)!;
        var good = Parameters(
            exemptions: [new { code = "test_medical", flag = "test_medical", exemptUpTo = new object[] { new { method = "percent_of_base", table = "test.medical_rate", @base = TestBasic } } },
                         new { code = "test_gratuity", irregularKind = "test_gratuity", exemptUpTo = new object[] { new { method = "fixed", table = "test.grat_cap" }, new { method = "percent_of_item", table = "test.grat_share" } } }],
            credit: new { kind = "test_education", effect = "reduce_income", limits = new object[] { new { method = "per_unit", table = "test.edu_child" } }, incomeLimit = new { table = "test.edu_limit", comparison = "below" } });
        Assert.Empty(catalog.Check(type, good));
        var read = TaxRulePolicy.Read(good);
        Assert.Equal(["test.bonus_rate", "test.edu_child", "test.edu_limit", "test.grat_cap", "test.grat_share", "test.medical_rate", "test.slab"], read.TableCodes());
        Assert.True(read.Credits[0].NeedsUnits);
        Assert.Equal(["test_basic"], read.Exemptions![0].ExemptUpTo[0].Base);

        // What the schema cannot say: one item per exemption; a code, flag and kind once; an exempt kind is slab income; a base exactly with percent_of_base.
        Assert.Contains(TaxRulePolicy.ExemptionItem, catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", irregularKind = "test_gratuity", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[0]"]);
        Assert.Contains(TaxRulePolicy.ExemptionItem, catalog.Check(type, Parameters(exemptions: [new { code = "a", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[0]"]);
        Assert.Contains(TaxRulePolicy.ExemptionRepeated, catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }, new { code = "a", flag = "g", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[1].code"]);
        Assert.Contains(TaxRulePolicy.ExemptionRepeated, catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }, new { code = "b", flag = "f", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[1].flag"]);
        Assert.Contains(TaxRulePolicy.ExemptionKindTreatment, catalog.Check(type, Parameters(exemptions: [new { code = "a", irregularKind = "test_bonus", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[0].irregularKind"]);
        Assert.Contains(TaxRulePolicy.ExemptionKindTreatment, catalog.Check(type, Parameters(exemptions: [new { code = "a", irregularKind = "unmapped", exemptUpTo = new object[] { new { method = "fixed", table = "t" } } }]))["exemptions[0].irregularKind"]);
        Assert.Contains(TaxRulePolicy.LimitBase, catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", exemptUpTo = new object[] { new { method = "percent_of_base", table = "t" } } }]))["exemptions[0].exemptUpTo[0].base"]);
        Assert.Contains(TaxRulePolicy.LimitBase, catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", exemptUpTo = new object[] { new { method = "fixed", table = "t", @base = TestBasic } } }]))["exemptions[0].exemptUpTo[0].base"]);
        // The schema keeps each list's own methods: per-unit is a credit's, a share of a base an exemption's.
        Assert.NotEmpty(catalog.Check(type, Parameters(exemptions: [new { code = "a", flag = "f", exemptUpTo = new object[] { new { method = "per_unit", table = "t" } } }])));
        Assert.NotEmpty(catalog.Check(type, Parameters(credit: new { kind = "k", effect = "reduce_income", limits = new object[] { new { method = "percent_of_base", table = "t" } } })));
        Assert.NotEmpty(catalog.Check(type, Parameters(credit: new { kind = "k", effect = "reduce_income", incomeLimit = new { table = "t", comparison = "above" } })));

        // A rule without the new parameters freezes exactly as before (nothing more is written), so a stored snapshot keeps its hash.
        var old = Parameters();
        var oldRule = TaxRulePolicy.Read(old);
        Assert.Null(oldRule.Exemptions);
        var json = JsonSerializer.Serialize(oldRule, PaySnapshotCodec.Options);
        Assert.DoesNotContain("exemptions", json, StringComparison.Ordinal);
        Assert.DoesNotContain("limits", json, StringComparison.Ordinal);
        Assert.DoesNotContain("incomeLimit", json, StringComparison.Ordinal);
        Assert.DoesNotContain("units", JsonSerializer.Serialize(new TaxCreditAmount("k", 1m), PaySnapshotCodec.Options), StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_PAY_17_review_findings_2_and_4_a_rule_with_credits_but_no_new_parameter_freezes_and_traces_exactly_as_before()
    {
        // The S1.54b form of a frozen credit, byte for byte: no needsUnits, no limits, no incomeLimit (review S1.54c finding 2).
        var zakat = new TaxCreditRule("zakat", TaxRulePolicy.ReduceIncome, null);
        var capped = new TaxCreditRule("test_donation", TaxRulePolicy.ReduceIncome, "test.cap");
        Assert.Equal("{\"kind\":\"zakat\",\"effect\":\"reduce_income\",\"capTable\":null}", JsonSerializer.Serialize(zakat, PaySnapshotCodec.Options));
        Assert.Equal("{\"kind\":\"test_donation\",\"effect\":\"reduce_income\",\"capTable\":\"test.cap\"}", JsonSerializer.Serialize(capped, PaySnapshotCodec.Options));
        var rule = Rule(credits: [zakat, capped]);
        var json = JsonSerializer.Serialize(rule, PaySnapshotCodec.Options);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<TaxRule>(json, PaySnapshotCodec.Options), PaySnapshotCodec.Options));
        Assert.DoesNotContain("needsUnits", json, StringComparison.Ordinal);

        // The trace of a capped credit without further limits reads as before S1.54c (review finding 4): verified 9,000, TEST cap 5,000.
        var outcome = TaxCalculation.Calculate(Frozen(rule, 1, [], [Ceiling("test.cap", 5_000m)], [new TaxCreditAmount("test_donation", 9_000m)]), [Line("BASIC", 100_000m)], From);
        Assert.Contains("credit test_donation: verified 9000, cap 5000: 5000", outcome.Steps);
    }

    [Fact]
    public void FR_HRM_PAY_19_G3_a_declared_count_and_its_verification_follow_the_rules()
    {
        Assert.Null(TaxDeclarationRules.CheckUnits(2, needed: true));
        Assert.Null(TaxDeclarationRules.CheckUnits(null, needed: false));
        Assert.Equal(TaxDeclarationRules.UnitsRequired, TaxDeclarationRules.CheckUnits(null, needed: true));
        Assert.Equal(TaxDeclarationRules.UnitsNotAllowed, TaxDeclarationRules.CheckUnits(1, needed: false));
        Assert.Equal(TaxDeclarationRules.UnitsInvalid, TaxDeclarationRules.CheckUnits(0, needed: true));
        Assert.Equal(TaxDeclarationRules.UnitsInvalid, TaxDeclarationRules.CheckUnits(TaxDeclarationRules.MostUnits + 1, needed: true));

        Assert.Null(TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null, 2), 100m, 2));
        Assert.Equal(("verifiedUnits", TaxDeclarationRules.UnitsRequired), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null), 100m, 2));
        Assert.Equal(("verifiedUnits", TaxDeclarationRules.UnitsNotAllowed), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null, 1), 100m, null));
        Assert.Equal(("verifiedUnits", TaxDeclarationRules.VerifiedUnitsAboveDeclared), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null, 3), 100m, 2));
        Assert.Equal(("reason", TaxDeclarationRules.ReasonRequired), TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, null, 1), 100m, 2));
        Assert.Null(TaxDeclarationRules.CheckDecision(new TaxLineDecision("verify", 100m, "one child left school", 1), 100m, 2));
        Assert.Equal(("verifiedUnits", TaxDeclarationRules.UnitsNotAllowed), TaxDeclarationRules.CheckDecision(new TaxLineDecision("reject", null, "no proof", 1), 100m, 2));
    }

    private static JsonElement Parameters(object[]? exemptions = null, object? credit = null) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["taxYearStartMonth"] = 7,
            ["tableDate"] = "tax_year_start",
            ["slabTable"] = "test.slab",
            ["base"] = new { include = TaxableFlags },
            ["projection"] = TaxProjection.RemainingMonthsEqual,
            ["credits"] = credit is null ? Array.Empty<object>() : new[] { credit },
            ["surcharge"] = new { method = "none" },
            ["minimumTax"] = new { method = "none" },
            ["rounding"] = new { unit = 1m, mode = "half_up" },
            ["refundsInMonth"] = false,
            ["refundAtTrueUp"] = false,
            ["irregularPayments"] = new
            {
                kinds = new object[] { new { kind = "test_gratuity", treatment = "in_month" }, new { kind = "test_bonus", treatment = "separate_rate", rateTable = "test.bonus_rate" } },
                arrearsOfEarlierYear = new { treatment = "in_month" },
            },
            ["exemptions"] = exemptions,
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));
}
