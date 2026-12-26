using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The income tax mechanism of slice S1.36a as pure rules (FR-HRM-PAY-17, -21, -22): the <c>tax_rule</c> parameters and their check, slab evaluation,
/// the two projection methods with their worked examples, monthly withholding over a whole tax year, a raise, a leaver, the true-up, credits, surcharge,
/// minimum tax, refunds and rounding.
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); none stands for any law (AS-4, R-002, R-235).</para>
/// </summary>
public sealed class TaxUnitTests
{
    // TEST ONLY, fictional: 0 up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15% of the excess.
    private static readonly SnapshotTable TestSlab = new("test.slab", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "slab",
    [
        new SnapshotTableRow(1, 0m, 600_000m, 0m, 0m, null),
        new SnapshotTableRow(2, 600_000m, 1_200_000m, 0m, 0.05m, null),
        new SnapshotTableRow(3, 1_200_000m, null, 30_000m, 0.15m, null),
    ]);

    private static readonly string[] PreTax = ["pre_tax_deduction"];

    private static readonly Dictionary<string, bool> Taxable = new() { ["taxable"] = true };

    private static TaxRule Rule(string projection = TaxProjection.RemainingMonthsEqual, decimal unit = 1m, bool refundsInMonth = false, bool refundAtTrueUp = false,
        IReadOnlyList<TaxCreditRule>? credits = null, TaxSurchargeRule? surcharge = null, string? minimum = null) =>
        new(7, TaxRulePolicy.TaxYearStart, "test.slab", ["taxable"], ["pre_tax_deduction"], ["exempt"], projection, credits ?? [],
            surcharge ?? new TaxSurchargeRule("none", null, null, null), minimum, unit, "half_up", refundsInMonth, refundAtTrueUp);

    private static TaxFrozen Frozen(TaxRule rule, int periodNo, decimal earlierTaxable, decimal earlierTax, string? trueUp = null, decimal prevIncome = 0m, decimal prevTax = 0m,
        IReadOnlyList<TaxCreditAmount>? credits = null, IReadOnlyList<SnapshotTable>? tables = null) =>
        new(null, null, Guid.CreateVersion7(), "test.tax_rule", rule, 2027, 12, 13 - periodNo, periodNo - 1, trueUp,
            [new TaxYearToDateLine("earning", ["taxable"], earlierTaxable), new TaxYearToDateLine("deduction", ["income_tax", "statutory"], earlierTax)],
            prevIncome, prevTax, credits ?? [], tables ?? [TestSlab]);

    private static StatutoryLine Basic(decimal amount) => new(Guid.CreateVersion7(), "BASIC", "earning", amount, Taxable);

    /// <summary>Runs a tax year month by month: the salary of each month, the leaver's month if any; returns each month's tax.</summary>
    private static List<decimal> Year(TaxRule rule, Func<int, decimal> salary, int? leaverMonth = null)
    {
        var taxes = new List<decimal>();
        decimal earlierTaxable = 0m, earlierTax = 0m;
        for (var month = 1; month <= (leaverMonth ?? 12); month++)
        {
            var trueUp = month == leaverMonth ? TaxFrozen.Leaver : month == 12 ? TaxFrozen.YearEnd : null;
            var outcome = TaxCalculation.Calculate(Frozen(rule, month, earlierTaxable, earlierTax, trueUp), [Basic(salary(month))]);
            Assert.True(outcome.Problem is null, outcome.Problem + "\n" + string.Join("\n", outcome.Steps));
            taxes.Add(outcome.Amount!.Value);
            Assert.Equal(earlierTaxable + salary(month), outcome.Facts[TaxCalculation.TaxableIncomeYtd]);
            Assert.Equal(earlierTax + outcome.Amount!.Value, outcome.Facts[TaxCalculation.TaxYtd]);
            earlierTaxable += salary(month);
            earlierTax += outcome.Amount!.Value;
        }

        return taxes;
    }

    [Fact]
    public void FR_HRM_PAY_17_twelve_months_of_a_constant_salary_take_exactly_the_annual_tax_of_the_test_table()
    {
        // By hand: 100,000 x 12 = 1,200,000 is the start of row 3: 30,000 + 15% x 0 = 30,000; 2,500 a month.
        var taxes = Year(Rule(), _ => 100_000m);
        Assert.All(taxes, t => Assert.Equal(2_500m, t));
        Assert.Equal(30_000m, taxes.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_17_a_raise_in_month_seven_changes_the_remaining_months_only_and_the_year_still_ends_on_the_annual_tax()
    {
        // By hand: months 1 to 6 at 100,000 take 2,500 each (15,000). Month 7 at 150,000: 600,000 + 150,000 + 150,000 x 5 = 1,500,000;
        // 30,000 + 15% x 300,000 = 75,000; (75,000 - 15,000) / 6 = 10,000 for months 7 to 12. Total 75,000 = the tax of the actual 1,500,000.
        var taxes = Year(Rule(), m => m < 7 ? 100_000m : 150_000m);
        Assert.Equal([2_500m, 2_500m, 2_500m, 2_500m, 2_500m, 2_500m, 10_000m, 10_000m, 10_000m, 10_000m, 10_000m, 10_000m], taxes);
        Assert.Equal(75_000m, taxes.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_17_the_last_month_trues_up_rounding_to_the_annual_figure_exactly()
    {
        // By hand, unit 0.01: 100,000.10 x 12 = 1,200,001.20: 30,000 + 15% x 1.20 = 30,000.18. Month 1: 30,000.18 / 12 = 2,500.015 to 2,500.02;
        // month 2: (30,000.18 - 2,500.02) / 11 = 2,500.0145 to 2,500.01; each month spreads what is left over the months left, and month 12 takes
        // the rest, so the year totals 30,000.18 exactly.
        var cents = Year(Rule(unit: 0.01m), _ => 100_000.10m);
        Assert.Equal([2_500.02m, 2_500.01m], cents.Take(2));
        Assert.All(cents, t => Assert.InRange(t, 2_500.00m, 2_500.03m));
        Assert.Equal(30_000.18m, cents.Sum());

        // With a whole-unit rule (unit 1): 100,008 x 12 = 1,200,096: 30,014.40; every month is whole and the year ends on the annual tax rounded
        // by the same rule (30,014): how the annual figure itself is rounded is the law's choice, left to the pack (R-235).
        var whole = Year(Rule(unit: 1m), _ => 100_008m);
        Assert.All(whole, t => Assert.Equal(decimal.Truncate(t), t));
        Assert.Equal(30_014m, whole.Sum());
    }

    [Fact]
    public void FR_HRM_PAY_17_a_leaver_trues_up_on_exit_and_a_refund_follows_the_rule()
    {
        // By hand: eight months at 100,000 took 2,500 each (20,000). Leaving in month 9 with 100,000: actual 900,000, 5% x 300,000 = 15,000;
        // due 15,000 - 20,000 = -5,000: refunded only when the rule allows a refund at the true-up, else 0.
        var refunded = Year(Rule(refundAtTrueUp: true), _ => 100_000m, leaverMonth: 9);
        Assert.Equal(-5_000m, refunded[^1]);
        Assert.Equal(15_000m, refunded.Sum());
        var kept = Year(Rule(refundAtTrueUp: false), _ => 100_000m, leaverMonth: 9);
        Assert.Equal(0m, kept[^1]);
        var outcome = TaxCalculation.Calculate(Frozen(Rule(refundAtTrueUp: true), 9, 800_000m, 20_000m, TaxFrozen.Leaver), [Basic(100_000m)]);
        Assert.True(outcome.Refund);
        Assert.Contains(outcome.Steps, s => s.StartsWith(TaxCalculation.YearEndAdjustment + ": leaver", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_17_a_negative_month_gives_zero_unless_the_rule_allows_refunds_in_the_month()
    {
        // Month 4 after three months that over-deducted (9,000 taken against 7,500 due): salary falls to 50,000: 300,000 + 50,000 x 9 = 750,000: 7,500;
        // (7,500 - 9,000) / 9 = -166.6667.
        var waits = TaxCalculation.Calculate(Frozen(Rule(), 4, 300_000m, 9_000m), [Basic(50_000m)]);
        Assert.Equal(0m, waits.Amount);
        Assert.False(waits.Refund);
        var refund = TaxCalculation.Calculate(Frozen(Rule(refundsInMonth: true), 4, 300_000m, 9_000m), [Basic(50_000m)]);
        Assert.Equal(-167m, refund.Amount);
        Assert.True(refund.Refund);
    }

    [Fact]
    public void FR_HRM_PAY_17_both_projection_methods_follow_their_worked_examples()
    {
        Assert.Equal(300_000m, TaxProjection.Projected(TaxProjection.RemainingMonthsEqual, 100_000m, 0m, 0, 4));
        Assert.Equal(220_000m, TaxProjection.Projected(TaxProjection.AnnualiseCurrent, 130_000m, 200_000m, 2, 3));
        Assert.Equal(0m, TaxProjection.Projected(TaxProjection.AnnualiseCurrent, 130_000m, 200_000m, 2, 1));

        // annualise_current in a month: earlier 9 x 100,000, this 200,000: average 110,000, two periods after this one: 220,000;
        // income 900,000 + 200,000 + 220,000 = 1,320,000: 30,000 + 15% x 120,000 = 48,000; deducted 22,500; (48,000 - 22,500) / 3 = 8,500.
        var outcome = TaxCalculation.Calculate(Frozen(Rule(TaxProjection.AnnualiseCurrent), 10, 900_000m, 22_500m), [Basic(200_000m)]);
        Assert.Equal(8_500m, outcome.Amount);
    }

    [Fact]
    public void FR_HRM_PAY_17_the_taxable_base_follows_the_rules_flags_and_never_counts_the_tax_itself()
    {
        var lines = new[]
        {
            Basic(100_000m),
            new StatutoryLine(Guid.CreateVersion7(), "PENSION", "deduction", 10_000m, new Dictionary<string, bool> { ["pre_tax_deduction"] = true }),
            new StatutoryLine(Guid.CreateVersion7(), "MEAL", "earning", 5_000m, new Dictionary<string, bool> { ["taxable"] = true, ["exempt"] = true }),
            new StatutoryLine(Guid.CreateVersion7(), "TRAVEL", "reimbursement", 7_000m, new Dictionary<string, bool>()),
            new StatutoryLine(Guid.CreateVersion7(), "OTHER", "earning", 3_000m, new Dictionary<string, bool> { ["taxable"] = false }),
            new StatutoryLine(Guid.CreateVersion7(), "LEVY", "deduction", 4_000m, new Dictionary<string, bool> { ["statutory"] = true, ["test_contribution"] = true }),
        };
        var outcome = TaxCalculation.Calculate(Frozen(Rule(), 1, 0m, 0m), lines);
        Assert.Equal(90_000m, outcome.Facts[TaxCalculation.TaxableIncomeYtd]);
        Assert.Contains(outcome.Steps, s => s.Contains("+ BASIC 100000", StringComparison.Ordinal) && s.Contains("- PENSION 10000", StringComparison.Ordinal) && !s.Contains("MEAL", StringComparison.Ordinal) && !s.Contains("LEVY", StringComparison.Ordinal));

        // Tax deducted earlier counts only from deduction lines flagged income_tax (review finding 7): an earning flagged income_tax is not tax withheld.
        var frozen = Frozen(Rule(), 2, 100_000m, 2_500m) with { YearToDate = [new TaxYearToDateLine("earning", ["taxable"], 100_000m), new TaxYearToDateLine("deduction", ["income_tax", "statutory"], 2_500m), new TaxYearToDateLine("earning", ["income_tax"], 9_999m)] };
        Assert.Equal(2_500m, TaxCalculation.Calculate(frozen, [Basic(100_000m)]).Amount);
    }

    [Fact]
    public void FR_HRM_PAY_22_previous_employer_income_and_tax_count_in_the_year()
    {
        // Joiner in month 7 at 100,000 after 600,000 elsewhere with 0 tax: 600,000 + 100,000 + 500,000 = 1,200,000: 30,000; / 6 = 5,000.
        var none = TaxCalculation.Calculate(Frozen(Rule(), 7, 0m, 0m, prevIncome: 600_000m), [Basic(100_000m)]);
        Assert.Equal(5_000m, none.Amount);

        // The same with 6,000 already deducted there: (30,000 - 6,000) / 6 = 4,000.
        var paid = TaxCalculation.Calculate(Frozen(Rule(), 7, 0m, 0m, prevIncome: 600_000m, prevTax: 6_000m), [Basic(100_000m)]);
        Assert.Equal(4_000m, paid.Amount);
        Assert.Equal(100_000m, paid.Facts[TaxCalculation.TaxableIncomeYtd]);
    }

    [Fact]
    public void FR_HRM_PAY_17_credits_surcharge_and_minimum_tax_follow_the_rule_in_order()
    {
        // TEST ONLY tables: cap 50,000 (ceiling), surcharge threshold 1,000,000 (ceiling) and rate 10% (rate), minimum tax 40,000 (ceiling).
        var cap = new SnapshotTable("test.cap", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "ceiling", [new SnapshotTableRow(1, null, null, 50_000m, null, null)]);
        var threshold = new SnapshotTable("test.threshold", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "ceiling", [new SnapshotTableRow(1, null, null, 1_000_000m, null, null)]);
        var rate = new SnapshotTable("test.rate", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "rate", [new SnapshotTableRow(1, null, null, null, 0.1m, null)]);
        var minimum = new SnapshotTable("test.minimum", Guid.CreateVersion7(), new DateOnly(2027, 7, 1), "ceiling", [new SnapshotTableRow(1, null, null, 40_000m, null, null)]);
        SnapshotTable[] tables = [TestSlab, cap, threshold, rate, minimum];
        var rule = Rule(
            credits: [new TaxCreditRule("test_income_credit", TaxRulePolicy.ReduceIncome, "test.cap"), new TaxCreditRule("test_tax_credit", TaxRulePolicy.ReduceTax, null)],
            surcharge: new TaxSurchargeRule(TaxRulePolicy.RateAboveThreshold, "test.rate", "test.threshold", TaxRulePolicy.OnTax));
        Assert.Equal(["test.cap", "test.rate", "test.slab", "test.threshold"], rule.TableCodes());

        // Month 12 (true-up), 1,300,000 earned; income credit 80,000 verified, capped at 50,000: 1,250,000; slab 30,000 + 15% x 50,000 = 37,500;
        // tax credit 2,500: 35,000; surcharge 10% of 35,000 (income above 1,000,000) = 3,500: 38,500; deducted 30,000: 8,500.
        var credits = new[] { new TaxCreditAmount("test_income_credit", 80_000m), new TaxCreditAmount("test_tax_credit", 2_500m) };
        var outcome = TaxCalculation.Calculate(Frozen(rule, 12, 1_200_000m, 30_000m, TaxFrozen.YearEnd, credits: credits, tables: tables), [Basic(100_000m)]);
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(8_500m, outcome.Amount);

        // On the income above the threshold instead: 10% x 250,000 = 25,000: 60,000 - 30,000 = 30,000.
        var onIncome = rule with { Surcharge = rule.Surcharge with { Base = TaxRulePolicy.OnIncomeAboveThreshold } };
        Assert.Equal(30_000m, TaxCalculation.Calculate(Frozen(onIncome, 12, 1_200_000m, 30_000m, TaxFrozen.YearEnd, credits: credits, tables: tables), [Basic(100_000m)]).Amount);

        // Minimum tax: 600,000 a year gives 0 by the slabs, the minimum 40,000 applies: 40,000 / 12 = 3,333.33 to 3,333.
        var low = Rule(minimum: "test.minimum");
        Assert.Equal(3_333m, TaxCalculation.Calculate(Frozen(low, 1, 0m, 0m, tables: tables), [Basic(50_000m)]).Amount);

        // An unverified (absent) credit changes nothing.
        Assert.Equal(TaxCalculation.Calculate(Frozen(Rule(), 1, 0m, 0m), [Basic(100_000m)]).Amount,
            TaxCalculation.Calculate(Frozen(rule with { Surcharge = new TaxSurchargeRule("none", null, null, null) }, 1, 0m, 0m, tables: tables), [Basic(100_000m)]).Amount);
    }

    [Fact]
    public void FR_HRM_PAY_17_slab_evaluation_names_the_table_version_and_row_and_refuses_what_it_cannot_read()
    {
        var (value, text, problem) = StatutoryTableValues.At(TestSlab, 900_000m, StatutoryTableValues.Slab);
        Assert.Null(problem);
        Assert.Equal(15_000m, value);
        Assert.Contains($"test.slab (version {TestSlab.TableId} from 2027-07-01) row 2", text, StringComparison.Ordinal);
        Assert.Equal(0m, StatutoryTableValues.At(TestSlab, 600_000m - 0.0001m, StatutoryTableValues.Slab).Value); // upper bound excluded
        Assert.Equal(30_000m, StatutoryTableValues.At(TestSlab, 1_200_000m, StatutoryTableValues.Slab).Value); // lower bound included
        Assert.Equal(TaxCalculation.TableKind, StatutoryTableValues.At(TestSlab, 1m, StatutoryTableValues.Rate).Problem);
        var gap = TestSlab with { Rows = [TestSlab.Rows[1]] };
        Assert.Equal(TaxCalculation.TableRowMissing, StatutoryTableValues.At(gap, 1m, StatutoryTableValues.Slab).Problem);

        // A missing table, a frozen problem and nothing frozen make the employee incomplete, never zero.
        var missing = TaxCalculation.Calculate(Frozen(Rule(), 1, 0m, 0m, tables: []), [Basic(1m)]);
        Assert.Equal((null, TaxCalculation.TableMissing), (missing.Amount, missing.Problem));
        Assert.Equal(TaxCalculation.NoRule, TaxCalculation.Calculate(TaxFrozen.Failed(TaxCalculation.NoRule, "no tax rule for tax year 2027", 2027), [Basic(1m)]).Problem);
        Assert.Equal(TaxCalculation.NotFrozen, TaxCalculation.Calculate(null, [Basic(1m)]).Problem);

        // A second income tax component of the same employee is refused, not charged twice (review finding 8).
        var levy = new StatutoryLine(Guid.CreateVersion7(), "TAX1", "deduction", 2_500m, new Dictionary<string, bool> { ["statutory"] = true, ["income_tax"] = true });
        Assert.Equal(TaxCalculation.SecondComponent, TaxCalculation.Calculate(Frozen(Rule(), 1, 0m, 0m), [Basic(100_000m), levy]).Problem);
    }

    [Theory]
    [InlineData(2_501.5, 1, "half_up", 2_502)]
    [InlineData(2_502.5, 1, "half_even", 2_502)]
    [InlineData(2_501.01, 10, "up", 2_510)]
    [InlineData(2_509.99, 10, "down", 2_500)]
    [InlineData(-166.6667, 1, "half_up", -167)]
    public void FR_HRM_PAY_17_the_period_amount_is_rounded_by_the_rules_unit_and_mode(double value, int unit, string mode, int expected) =>
        Assert.Equal((decimal)expected, TaxCalculation.Round((decimal)value, unit, mode));

    [Fact]
    public void FR_HRM_PAY_21_the_tax_rule_is_a_policy_type_checked_beyond_its_schema_with_no_value_filled_in()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new TaxRuleCheck()]);
        var type = catalog.Find(TaxRulePolicy.PolicyType)!;
        Assert.Equal(PolicyType.One, type.Cardinality);
        var good = Parameters();
        Assert.Empty(catalog.Check(type, good));
        var read = TaxRulePolicy.Read(good);
        Assert.Equal((7, "tax_year_start", "test.slab", "remaining_months_equal", 1m, "half_up", false, false), (read.TaxYearStartMonth, read.TableDate, read.SlabTable, read.Projection, read.RoundingUnit, read.RoundingMode, read.RefundsInMonth, read.RefundAtTrueUp));
        Assert.Equal(["taxable"], read.Include);
        Assert.Equal(["pre_tax_deduction"], read.Subtract);
        Assert.Equal(["exempt"], read.Exclude);
        Assert.Equal([new TaxCreditRule("test_credit", "reduce_tax", "test.cap")], read.Credits);
        Assert.Equal(new TaxSurchargeRule("none", null, null, null), read.Surcharge);
        Assert.Null(read.MinimumTaxTable);

        // Nothing has a default: an empty object names every required parameter.
        using (var empty = JsonDocument.Parse("{}"))
        {
            var errors = catalog.Check(type, empty.RootElement);
            Assert.Equal(12, errors.Count); // S1.36b adds irregularPayments
        }

        Assert.DoesNotContain("\"default\"", type.Schema.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(TaxRulePolicy.SurchargeTablesMissing, catalog.Check(type, Parameters(surcharge: new { method = "rate_above_threshold" }))["surcharge.rateTable"]);
        Assert.Contains(TaxRulePolicy.SurchargeTablesNotAllowed, catalog.Check(type, Parameters(surcharge: new { method = "none", rateTable = "test.rate" }))["surcharge.rateTable"]);
        Assert.Contains(TaxRulePolicy.MinimumTableMissing, catalog.Check(type, Parameters(minimum: new { method = "table" }))["minimumTax.table"]);
        Assert.Contains(TaxRulePolicy.CreditKindRepeated, catalog.Check(type, Parameters(credits: [new { kind = "a", effect = "reduce_tax" }, new { kind = "a", effect = "reduce_income" }]))["credits[1].kind"]);
        Assert.Contains(TaxRulePolicy.FlagInTwoLists, catalog.Check(type, Parameters(include: ["taxable"], exclude: ["taxable"]))["base.include"]);
        Assert.Contains(TaxRulePolicy.RoundingUnitNotPositive, catalog.Check(type, Parameters(unit: 0m))["rounding.unit"]);
        Assert.NotEmpty(catalog.Check(type, Parameters(projection: "some_other_method")));
    }

    [Fact]
    public void FR_HRM_PAY_17_every_tax_key_and_parameter_title_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var pol = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Policies/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        Assert.All([.. TaxCalculation.ProblemKeys, .. TaxRulePolicy.CheckKeys, .. TaxElections.ServiceKeys], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
        var (pen, pur) = (Read(Path.Combine(pol, "policies.en.json")), Read(Path.Combine(pol, "policies.ur.json")));
        var type = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)]).Find(TaxRulePolicy.PolicyType)!;
        var titles = System.Text.RegularExpressions.Regex.Matches(type.Schema.GetRawText(), "\"title\":\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(62, titles.Count); // S1.36b adds the irregular-payment titles; S1.54c the exemptions and the credit limits (14); S1.54d the elections (6) and the taxpayer class test (9)
        Assert.All(titles, k => Assert.True(pen.ContainsKey(k) && pur.ContainsKey(k), k));
    }

    [Fact]
    public void FR_HRM_PAY_17_the_engine_takes_a_negative_tax_only_as_a_refund_the_rule_allowed()
    {
        var component = Guid.CreateVersion7();
        var basic = Guid.CreateVersion7();
        var structure = Guid.CreateVersion7();
        var start = new DateOnly(2027, 7, 1);
        var end = new DateOnly(2027, 7, 31);
        static SnapshotVersion V(Guid id, string method, Dictionary<string, bool> flags) =>
            new(id, new DateOnly(2027, 1, 1), null, method, null, [], null, "none", null, null, flags, null);
        PaySnapshot Snap(bool refund) => new(
            PayEngine.Version,
            new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2027, 1, start, end, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Guid.CreateVersion7(), "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(start, end)]),
            [], new SnapshotDays(false, []),
            [new SnapshotCompensation(Guid.CreateVersion7(), structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(basic, 1_000m, null, null)])],
            [new SnapshotStructureRow(Guid.CreateVersion7(), structure, basic, 1, null, null, true, "PKR", new DateOnly(2026, 1, 1), null),
             new SnapshotStructureRow(Guid.CreateVersion7(), structure, component, 2, null, null, true, "PKR", new DateOnly(2026, 1, 1), null)],
            [new SnapshotComponent(basic, "BASIC", "earning", 1, [V(Guid.CreateVersion7(), "fixed", Taxable)]),
             new SnapshotComponent(component, "TAX", "deduction", 2, [V(Guid.CreateVersion7(), "manual", new() { ["statutory"] = true, ["income_tax"] = true })])],
            [], [], [],
            new Dictionary<string, JsonElement> { ["income_tax"] = JsonSerializer.SerializeToElement(new { refund }) });
        var allowed = PayEngine.Calculate(Snap(true), [new NegativeTax()]);
        Assert.True(allowed.Complete);
        Assert.Equal(-50m, allowed.Lines.Single(l => l.Code == "TAX").Amount);
        Assert.Equal(1_050m, allowed.Net);
        var refused = PayEngine.Calculate(Snap(false), [new NegativeTax()]);
        Assert.Contains(refused.Problems, p => p.Key == PayEngine.StatutoryNegative);
    }

    private sealed class NegativeTax : IStatutoryCalculator
    {
        public string Code => "income_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("income_tax");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context) =>
            new(-50m, null, ["test refund"], null, context.Frozen!.Value.GetProperty("refund").GetBoolean());
    }

    private static JsonElement Parameters(object? surcharge = null, object? minimum = null, object[]? credits = null, string[]? include = null, string[]? exclude = null,
        decimal unit = 1m, string projection = TaxProjection.RemainingMonthsEqual) =>
        JsonSerializer.SerializeToElement(new
        {
            taxYearStartMonth = 7,
            tableDate = "tax_year_start",
            slabTable = "test.slab",
            @base = new { include = include ?? ["taxable"], subtract = PreTax, exclude = exclude ?? ["exempt"] },
            projection,
            credits = credits ?? [new { kind = "test_credit", effect = "reduce_tax", capTable = "test.cap" }],
            surcharge = surcharge ?? new { method = "none" },
            minimumTax = minimum ?? new { method = "none" },
            rounding = new { unit, mode = "half_up" },
            refundsInMonth = false,
            refundAtTrueUp = false,
            irregularPayments = new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
        });

    /// <summary>S1.83b (R-2129): what the lock compares: the money of the tax year to date, not how it was listed; a component without a flag is in no tax base.</summary>
    [Fact]
    public void FR_HRM_CPL_05_S183b_two_year_to_date_readings_are_the_same_when_the_flagged_money_is_the_same()
    {
        string[] taxable = ["taxable"];
        string[] tax = ["statutory", "income_tax"];
        TaxYearToDateLine[] one = [new("earning", taxable, 100m), new("deduction", tax, 10m)];
        Assert.True(TaxYearToDate.Same(one, [new("deduction", ["income_tax", "statutory"], 10m), new("earning", taxable, 60m), new("earning", taxable, 40m) { RelatesTo = 2025 }]));
        Assert.True(TaxYearToDate.Same(one, [.. one, new("reimbursement", [], 500m), new("earning", ["other"], 5m), new("earning", ["other"], -5m)])); // an expense paid back; lines that add up to nothing
        Assert.False(TaxYearToDate.Same(one, [.. one, new("earning", taxable, 120m, "test_bonus")])); // a bonus run locked since
        Assert.False(TaxYearToDate.Same(one, [one[0]]));
        Assert.False(TaxYearToDate.Same(one, [new("earning", taxable, 100m, null, false, true), one[1]])); // arrears are another kind of money
        Assert.True(TaxYearToDate.Same([], []));
    }
}
