using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The gratuity mechanism of slice S1.37b as pure rules (FR-HRM-PAY-26, FR-HRM-CMP-04, -07): the <c>gratuity</c> parameters and their check, the length of service,
/// how a part year counts, the wage from the compensation or the average of final results, the amount by formula or by a slab table, the cap, rounding, entitlement and
/// the problems that leave the figure incomplete.
/// <para><b>Every policy, table and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, tables <c>test.*</c>); none stands for any law, gratuity
/// formula, minimum service or entitlement (AS-4, R-002, R-239).</para>
/// </summary>
public sealed class GratuityUnitTests
{
    private static readonly DateOnly Start = new(2020, 3, 15);
    private static readonly string[] WageFlag = ["test_gratuity_wage"];
    private static readonly string[] Absconding = ["absconding"];
    private static readonly string[] Sections = ["service", "wage", "amount", "cap", "rounding"];

    /// <summary>TEST ONLY: minimum 12 months, absconding earns nothing, a part year of more than 6 months counts, wage = compensation flagged test_gratuity_wage,
    /// one wage per counted year, cap from a table, rounded to 1 half up.</summary>
    private static GratuityRule Rule(
        string partYear = "threshold", int? threshold = 6, string? comparison = "more_than", GratuityWage? wage = null, GratuityAmountRule? amount = null,
        GratuityCap? cap = null, decimal unit = 1m, string mode = "half_up", string entitlement = "service") => new(
        new GratuityEntitlement(entitlement, 12, Absconding, false),
        new GratuityService(partYear, threshold, comparison),
        wage ?? new GratuityWage("compensation", WageFlag, [], null, null),
        amount ?? new GratuityAmountRule("formula", "$wage", null),
        cap ?? new GratuityCap("table", "test.gratuity_cap"),
        unit,
        mode);

    private static SnapshotTable Cap(decimal value) => new("test.gratuity_cap", Guid.CreateVersion7(), new DateOnly(2020, 1, 1), "ceiling", [new SnapshotTableRow(1, null, null, value, null, null)]);

    /// <summary>TEST ONLY: half a wage per counted year below 5 years, then 2.5 wages plus one wage per year from 5.</summary>
    private static SnapshotTable Slab() => new("test.gratuity_wages", Guid.CreateVersion7(), new DateOnly(2020, 1, 1), "slab",
        [new SnapshotTableRow(1, 0m, 5m, 0m, 0.5m, null), new SnapshotTableRow(2, 5m, null, 2.5m, 1m, null)]);

    private static GratuityWagePart Part(string code, decimal? amount, string kind = "earning", string source = "compensation", DateOnly? on = null, params string[] flags) =>
        new(source, on ?? new DateOnly(2024, 9, 1), code, kind, flags, amount);

    private static IReadOnlyList<GratuityWagePart> Compensation() => [Part("BASIC", 60_000m, flags: "test_gratuity_wage"), Part("HOUSE", 20_000m)];

    private static GratuityFrozen Frozen(DateOnly asOf, GratuityRule? rule = null, IReadOnlyList<GratuityWagePart>? parts = null, IReadOnlyList<SnapshotTable>? tables = null,
        string? kind = null, bool? ruleMet = null, int periods = 0, DateOnly? end = null, string? problem = null) =>
        new(asOf, Start, end ?? asOf, kind, "test_gratuity", Guid.CreateVersion7(), rule ?? Rule(), ruleMet, "PKR", parts ?? Compensation(), periods, tables ?? [Cap(500_000m)], problem, problem is null ? null : "detail");

    [Fact]
    public void G7_FR_HRM_PAY_26_R_3765_a_reason_for_leaving_the_company_named_earns_nothing_and_a_missing_one_is_never_guessed()
    {
        // TEST ONLY policy and reasons: 5 counted years x 60,000 = 300,000 unless the reason recorded is one the policy names.
        var asOf = new DateOnly(2024, 9, 15);
        IReadOnlyList<string> named = ["test_misconduct"];
        GratuityOutcome Of(string? kind, string? reason) => GratuityCalculation.Calculate(Frozen(asOf, kind: kind) with { ExitReason = GratuityExitReason.Of(named, kind, reason) });
        var excluded = Of("termination", "test_misconduct");
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.ExitReasonExcluded), (excluded.Status, excluded.Amount, excluded.ReasonKey));
        Assert.DoesNotContain(excluded.Steps, x => x.Contains("test_misconduct", StringComparison.Ordinal)); // the reason itself is not for everybody who reads the figure
        Assert.Equal(300_000m, Of("termination", "test_redundancy").Amount);
        Assert.Equal(300_000m, Of("resignation", null).Amount); // only a termination needs its reason
        var missing = Of("termination", null);
        Assert.Equal((GratuityAmount.Incomplete, (decimal?)null, GratuityCalculation.ExitReasonMissing), (missing.Status, missing.Amount, missing.ReasonKey));
        Assert.Null(GratuityExitReason.Of([], "termination", "test_misconduct")); // no reason named: everything as before
        Assert.Null(GratuityExitReason.Of(named, null, null)); // nobody is leaving: the figure of today
    }

    [Fact]
    public void FR_HRM_PAY_26_FR_HRM_CMP_07_the_gratuity_at_three_dates_matches_a_hand_worked_table()
    {
        // TEST ONLY policy and figures. Service from 15 March 2020; wage 60,000 (BASIC flagged, HOUSE not); one wage per counted year; cap 500,000.
        //   10 Mar 2021: 11 months 24 days            -> below the 12-month minimum: not entitled, 0
        //   14 Sep 2024: 4 years 6 months 0 days      -> part year not more than 6 months: 4 counted years -> 240,000
        //   15 Sep 2024: 4 years 6 months 1 day       -> part year more than 6 months: 5 counted years    -> 300,000
        //   14 Mar 2032: 12 years                     -> 720,000 above the cap                             -> 500,000
        var early = GratuityCalculation.Calculate(Frozen(new DateOnly(2021, 3, 10)));
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.BelowMinimum), (early.Status, early.Amount, early.ReasonKey));
        Assert.Equal((0, 11, 24), (early.Service!.Years, early.Service.Months, early.Service.Days));

        var even = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14)));
        Assert.Equal((GratuityAmount.Calculated, 240_000m, 4m, 60_000m), (even.Status, even.Amount, even.CountedYears, even.Wage));
        Assert.Equal((4, 6, 0), (even.Service!.Years, even.Service.Months, even.Service.Days));

        var over = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15)));
        Assert.Equal((GratuityAmount.Calculated, 300_000m, 5m), (over.Status, over.Amount, over.CountedYears));
        Assert.Contains(over.Steps, s => s.Contains("+ BASIC 60000", StringComparison.Ordinal));
        Assert.DoesNotContain(over.Steps, s => s.Contains("HOUSE", StringComparison.Ordinal));

        var capped = GratuityCalculation.Calculate(Frozen(new DateOnly(2032, 3, 14)));
        Assert.Equal((GratuityAmount.Calculated, 500_000m, 12m), (capped.Status, capped.Amount, capped.CountedYears));
        Assert.Contains(capped.Steps, s => s.Contains("above the cap 500000", StringComparison.Ordinal));

        // Rounding comes before the cap, so a cap that is not a multiple of the unit is never passed (review S1.37b finding 5).
        var oddCap = GratuityCalculation.Calculate(Frozen(new DateOnly(2032, 3, 14), tables: [Cap(500_000.50m)]));
        Assert.Equal(500_000.50m, oddCap.Amount);
    }

    [Fact]
    public void FR_HRM_CMP_07_service_is_counted_in_completed_years_months_and_days_with_both_ends_included()
    {
        Assert.Equal(new ServiceLength(0, 0, 1, 1), ServiceLength.Between(new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 1)));
        Assert.Equal(new ServiceLength(0, 0, 0, 0), ServiceLength.Between(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 1)));
        Assert.Equal(new ServiceLength(1, 0, 0, 366), ServiceLength.Between(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)));
        // A month from a day a shorter month lacks ends on that month's last day (review S1.37b finding 4).
        Assert.Equal(new ServiceLength(0, 0, 29, 29), ServiceLength.Between(new DateOnly(2020, 1, 31), new DateOnly(2020, 2, 28))); // one day short of 29 February
        Assert.Equal(new ServiceLength(0, 1, 0, 30), ServiceLength.Between(new DateOnly(2020, 1, 31), new DateOnly(2020, 2, 29)));
        Assert.Equal(new ServiceLength(0, 1, 0, 29), ServiceLength.Between(new DateOnly(2021, 1, 31), new DateOnly(2021, 2, 28)));
        Assert.Equal(new ServiceLength(0, 11, 30, 365), ServiceLength.Between(new DateOnly(2020, 2, 29), new DateOnly(2021, 2, 27)));
        Assert.Equal(new ServiceLength(1, 0, 0, 366), ServiceLength.Between(new DateOnly(2020, 2, 29), new DateOnly(2021, 2, 28)));
        Assert.Equal(new ServiceLength(2, 11, 30, 1094), ServiceLength.Between(new DateOnly(2021, 1, 1), new DateOnly(2023, 12, 30)));
    }

    [Fact]
    public void FR_HRM_CMP_07_a_part_year_counts_as_the_policy_says()
    {
        var sixMonths = new ServiceLength(4, 6, 0, 0);
        var sixMonthsOneDay = new ServiceLength(4, 6, 1, 0);
        var fiveMonths = new ServiceLength(4, 5, 30, 0);
        Assert.Equal(4m, GratuityCalculation.Counted(new GratuityService("whole_years", null, null), sixMonthsOneDay));
        Assert.Equal(5m, GratuityCalculation.Counted(new GratuityService("threshold", 6, "at_least"), sixMonths));
        Assert.Equal(4m, GratuityCalculation.Counted(new GratuityService("threshold", 6, "at_least"), fiveMonths));
        Assert.Equal(4m, GratuityCalculation.Counted(new GratuityService("threshold", 6, "more_than"), sixMonths));
        Assert.Equal(5m, GratuityCalculation.Counted(new GratuityService("threshold", 6, "more_than"), sixMonthsOneDay));
        Assert.Equal(4.5m, GratuityCalculation.Counted(new GratuityService("months_fraction", null, null), sixMonthsOneDay));
        Assert.Equal(4m + (5m / 12m), GratuityCalculation.Counted(new GratuityService("months_fraction", null, null), fiveMonths)); // exact twelfths (review S1.37b finding 2)

        // TEST ONLY: 60,000 per counted year over 4 years 5 months is 240,000 + 25,000 = 265,000 exactly; the figure shown is 4.4167.
        var twelfths = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 8, 14), Rule(partYear: "months_fraction", threshold: null, comparison: null, cap: new GratuityCap("none", null))));
        Assert.Equal((265_000m, 4.4167m), (twelfths.Amount!.Value, twelfths.CountedYears!.Value));
    }

    [Fact]
    public void FR_HRM_PAY_26_the_amount_by_a_slab_table_of_wages_by_counted_years()
    {
        // TEST ONLY: 4 counted years -> 0 + 0.5 x 4 = 2 wages = 120,000; 7 counted years -> 2.5 + 1 x 2 = 4.5 wages = 270,000.
        var rule = Rule(partYear: "whole_years", threshold: null, comparison: null, amount: new GratuityAmountRule("table", null, "test.gratuity_wages"), cap: new GratuityCap("none", null));
        var four = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), rule, tables: [Slab()]));
        Assert.Equal((GratuityAmount.Calculated, 120_000m), (four.Status, four.Amount));
        Assert.Contains(four.Steps, s => s.Contains("test.gratuity_wages", StringComparison.Ordinal) && s.Contains("row 1", StringComparison.Ordinal));
        var seven = GratuityCalculation.Calculate(Frozen(new DateOnly(2027, 3, 14), rule, tables: [Slab()]));
        Assert.Equal(270_000m, seven.Amount);

        var missing = GratuityCalculation.Calculate(Frozen(new DateOnly(2027, 3, 14), rule, tables: []));
        Assert.Equal((GratuityAmount.Incomplete, (decimal?)null, GratuityCalculation.TableMissing), (missing.Status, missing.Amount, missing.ReasonKey));
        var wrongKind = GratuityCalculation.Calculate(Frozen(new DateOnly(2027, 3, 14), rule, tables: [Slab() with { Kind = "rate" }]));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.TableKind), (wrongKind.Status, wrongKind.ReasonKey));
        var gap = GratuityCalculation.Calculate(Frozen(new DateOnly(2027, 3, 14), rule, tables: [Slab() with { Rows = [new SnapshotTableRow(1, 0m, 5m, 0m, 0.5m, null)] }]));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.TableRowMissing), (gap.Status, gap.ReasonKey));
    }

    [Fact]
    public void FR_HRM_PAY_26_the_wage_is_the_average_of_the_last_final_results_as_the_policy_says()
    {
        // TEST ONLY: three periods: BASIC 50,000, 50,000 and 62,000 less a flagged deduction of 2,000 in the last -> (50,000 + 50,000 + 62,000 - 2,000) / 3 = 53,333.3333.
        var wage = new GratuityWage("results", WageFlag, ["test_never"], 3, "incomplete");
        var rule = Rule(wage: wage, cap: new GratuityCap("none", null), partYear: "whole_years", threshold: null, comparison: null);
        GratuityWagePart R(string code, decimal amount, int month, string kind = "earning", params string[] flags) =>
            Part(code, amount, kind, "period 2024/" + month, new DateOnly(2024, month, 28), flags);
        IReadOnlyList<GratuityWagePart> parts =
        [
            R("BASIC", 50_000m, 6, "earning", "test_gratuity_wage"), R("BASIC", 50_000m, 7, "earning", "test_gratuity_wage"), R("BASIC", 62_000m, 8, "earning", "test_gratuity_wage"),
            R("UNPAID", 2_000m, 8, "deduction", "test_gratuity_wage"), R("BONUS", 9_000m, 8, "earning", "test_gratuity_wage", "test_never"), R("TAX", 5_000m, 8, "deduction"),
            R("TEST_ER", 1_000m, 8, "employer_contribution", "test_gratuity_wage"),
        ];
        var full = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), rule, parts, periods: 3));
        Assert.Equal((GratuityAmount.Calculated, 53_333.3333m, 213_333m), (full.Status, full.Wage, full.Amount)); // 4 years x 53,333.3333 = 213,333.3332, rounded to 1
        Assert.Contains(full.Steps, s => s.Contains("160000 / 3 = 53333.3333", StringComparison.Ordinal));

        var shortIncomplete = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), rule, parts.Where(p => p.On.Month == 8).ToList(), periods: 1));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.WageHistoryShort), (shortIncomplete.Status, shortIncomplete.ReasonKey));
        var available = Rule(wage: wage with { ShortHistory = "average_available" }, cap: new GratuityCap("none", null), partYear: "whole_years", threshold: null, comparison: null);
        var shortAverage = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), available, parts.Where(p => p.On.Month == 8).ToList(), periods: 1));
        Assert.Equal((GratuityAmount.Calculated, 60_000m, 240_000m), (shortAverage.Status, shortAverage.Wage, shortAverage.Amount));

        var none = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), rule, [], periods: 0));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.NoWage), (none.Status, none.ReasonKey));
        var noFlaggedLine = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), available, [R("HOUSE", 20_000m, 8)], periods: 1)); // never a calculated zero (review S1.37b finding 1)
        Assert.Equal((GratuityAmount.Incomplete, (decimal?)null, GratuityCalculation.NoWage), (noFlaggedLine.Status, noFlaggedLine.Amount, noFlaggedLine.ReasonKey));
        var negative = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 14), available, [R("UNPAID", 2_000m, 8, "deduction", "test_gratuity_wage")], periods: 1));
        Assert.Equal((GratuityAmount.Calculated, 0m, 0m), (negative.Status, negative.Wage, negative.Amount));
    }

    [Fact]
    public void FR_HRM_PAY_26_nothing_is_earned_with_the_reason_and_a_missing_rule_is_never_zero()
    {
        var asOf = new DateOnly(2024, 9, 15);
        var excluded = GratuityCalculation.Calculate(Frozen(asOf, kind: "absconding"));
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.SeparationExcluded), (excluded.Status, excluded.Amount, excluded.ReasonKey));
        var resigned = GratuityCalculation.Calculate(Frozen(asOf, kind: "resignation"));
        Assert.Equal((GratuityAmount.Calculated, 300_000m), (resigned.Status, resigned.Amount));
        var ruleNotMet = GratuityCalculation.Calculate(Frozen(asOf, ruleMet: false));
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.RuleNotMet), (ruleNotMet.Status, ruleNotMet.Amount, ruleNotMet.ReasonKey));
        var ruleMet = GratuityCalculation.Calculate(Frozen(asOf, ruleMet: true));
        Assert.Equal(300_000m, ruleMet.Amount);
        var noScheme = GratuityCalculation.Calculate(Frozen(asOf, new GratuityRule(new GratuityEntitlement("none", null, [], false), null, null, null, null, null, null)));
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.NoScheme), (noScheme.Status, noScheme.Amount, noScheme.ReasonKey));

        var noRule = GratuityCalculation.Calculate(new GratuityFrozen(asOf, Start, asOf, null, null, null, null, null, null, [], 0, [], GratuityCalculation.NoRule, "no gratuity policy applies"));
        Assert.Equal((GratuityAmount.RuleMissing, (decimal?)null, GratuityCalculation.NoRule), (noRule.Status, noRule.Amount, noRule.ReasonKey));
        var unreadable = GratuityCalculation.Calculate(Frozen(asOf) with { Rule = null });
        Assert.Equal((GratuityAmount.Incomplete, (decimal?)null, GratuityCalculation.RuleInvalid), (unreadable.Status, unreadable.Amount, unreadable.ReasonKey));
        var currency = GratuityCalculation.Calculate(Frozen(asOf, problem: GratuityCalculation.TableCurrency));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.TableCurrency), (currency.Status, currency.ReasonKey));
    }

    [Fact]
    public void FR_HRM_PAY_26_a_wage_without_a_fixed_amount_or_a_failing_formula_leaves_the_figure_incomplete_and_rounding_follows_the_policy()
    {
        var asOf = new DateOnly(2024, 9, 14); // 4 counted years
        var notFixed = GratuityCalculation.Calculate(Frozen(asOf, parts: [Part("BASIC", null, flags: "test_gratuity_wage")]));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.WageNotFixed), (notFixed.Status, notFixed.ReasonKey));
        var noFlag = GratuityCalculation.Calculate(Frozen(asOf, parts: [Part("HOUSE", 20_000m)]));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.NoWage), (noFlag.Status, noFlag.ReasonKey));
        var divide = GratuityCalculation.Calculate(Frozen(asOf, Rule(amount: new GratuityAmountRule("formula", "$wage / ($counted_years - $counted_years)", null))));
        Assert.Equal((GratuityAmount.Incomplete, GratuityCalculation.FormulaFailed), (divide.Status, divide.ReasonKey));

        // TEST ONLY: a third of a 100,000 wage per counted year x 4 = 133,333.3332 (four places per operation), then the policy's rounding.
        IReadOnlyList<GratuityWagePart> wage = [Part("BASIC", 100_000m, flags: "test_gratuity_wage")];
        decimal? Rounded(decimal unit, string mode) =>
            GratuityCalculation.Calculate(Frozen(asOf, Rule(amount: new GratuityAmountRule("formula", "$wage / 3", null), cap: new GratuityCap("none", null), unit: unit, mode: mode), wage)).Amount;
        Assert.Equal(133_330m, Rounded(10m, "half_up"));
        Assert.Equal(133_340m, Rounded(10m, "up"));
        Assert.Equal(133_333m, Rounded(1m, "down"));
        Assert.Equal(133_333.33m, Rounded(0.01m, "half_even"));
    }

    [Fact]
    public void FR_HRM_POL_04_the_gratuity_type_has_no_default_and_its_check_names_each_wrong_field()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new GratuityCheck()]);
        var type = catalog.Find(GratuityPolicy.PolicyType)!;
        Assert.Equal("one", type.Cardinality);
        Assert.DoesNotContain("\"default\"", type.Schema.GetRawText(), StringComparison.Ordinal);

        static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);
        var service = new { partYear = "threshold", thresholdMonths = 6, comparison = "more_than" };
        var wage = new { source = "results", include = WageFlag, periods = 3, shortHistory = "incomplete" };
        var amount = new { method = "formula", formula = "$wage * 1" };
        var cap = new { method = "none" };
        var rounding = new { unit = 1, mode = "half_up" };
        var entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Absconding };
        var good = P(new { entitlement, service, wage, amount, cap, rounding });
        Assert.Empty(catalog.Check(type, good));
        var read = GratuityPolicy.Read(good);
        Assert.Equal((12, "threshold", "results", 3, "formula"), (read.Entitlement.MinimumServiceMonths, read.Service!.PartYear, read.Wage!.Source, read.Wage.Periods, read.Amount!.Method));

        Assert.Contains("parameters.entitlement", catalog.Check(type, P(new { })).Keys); // nothing is filled in for you
        Assert.Empty(catalog.Check(type, P(new { entitlement = new { method = "none" } })));
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement = new { method = "none" }, cap }))["cap"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement = new { method = "none", minimumServiceMonths = 12 } }))["entitlement.minimumServiceMonths"]);
        var bare = catalog.Check(type, P(new { entitlement }));
        Assert.All(Sections, k => Assert.Contains(GratuityPolicy.Fields, bare[k]));
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement = new { method = "service", minimumServiceMonths = 12 }, service, wage, amount, cap, rounding }))["entitlement.excludedSeparationKinds"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service = new { partYear = "threshold" }, wage, amount, cap, rounding }))["service.thresholdMonths"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service = new { partYear = "whole_years", comparison = "at_least" }, wage, amount, cap, rounding }))["service.comparison"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service, wage = new { source = "results", include = WageFlag }, amount, cap, rounding }))["wage.periods"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service, wage = new { source = "compensation", include = WageFlag, periods = 3 }, amount, cap, rounding }))["wage.periods"]);
        Assert.Contains(GratuityPolicy.FlagInTwoLists, catalog.Check(type, P(new { entitlement, service, wage = new { source = "compensation", include = WageFlag, exclude = WageFlag }, amount, cap, rounding }))["wage.include"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service, wage, amount = new { method = "table", formula = "$wage" }, cap, rounding }))["amount.table"]);
        Assert.Contains(GratuityPolicy.FormulaNames, catalog.Check(type, P(new { entitlement, service, wage, amount = new { method = "formula", formula = "BASIC * $counted_years" }, cap, rounding }))["amount.formula"]);
        Assert.Contains(GratuityPolicy.FormulaNames, catalog.Check(type, P(new { entitlement, service, wage, amount = new { method = "formula", formula = "$paid_days" }, cap, rounding }))["amount.formula"]);
        Assert.Contains(FormulaLanguage.Syntax, catalog.Check(type, P(new { entitlement, service, wage, amount = new { method = "formula", formula = "$wage *" }, cap, rounding }))["amount.formula"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(new { entitlement, service, wage, amount, cap = new { method = "table" }, rounding }))["cap.table"]);
        Assert.Contains(GratuityPolicy.RoundingUnitNotPositive, catalog.Check(type, P(new { entitlement, service, wage, amount, cap, rounding = new { unit = 0, mode = "up" } }))["rounding.unit"]);
        var badRule = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Absconding, rule = new { conditions = new[] { new { attribute = "planet", @operator = "in", values = WageFlag } } } };
        Assert.Contains("entitlement.rule", catalog.Check(type, P(new { entitlement = badRule, service, wage, amount, cap, rounding })).Keys);
    }

    [Fact]
    public void FR_HRM_PAY_26_every_gratuity_key_and_parameter_title_has_an_English_and_an_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var pol = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Policies/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        Assert.All([.. GratuityCalculation.ProblemKeys, .. GratuityPolicy.CheckKeys, .. ContributionPreviewKeys.All, "permissions." + GratuityPermissions.Read], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
        var (pen, pur) = (Read(Path.Combine(pol, "policies.en.json")), Read(Path.Combine(pol, "policies.ur.json")));
        var type = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)]).Find(GratuityPolicy.PolicyType)!;
        var titles = System.Text.RegularExpressions.Regex.Matches(type.Schema.GetRawText(), "\"title\":\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(29, titles.Count); // S1.54c adds the employer-fund exclusion (3), G7 the excluded reasons for leaving (1)
        Assert.All([.. titles, "hrm.policy.type.gratuity"], k => Assert.True(pen.ContainsKey(k) && pur.ContainsKey(k), k));
    }
}
