using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Infrastructure.Policies;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Slice S1.54 part c, gaps G6 and G7 (CR-126 S1.54c detail e, f; FR-HRM-PAY-26, FR-HRM-CMP-07) as pure rules: the gratuity wage as the highest of the last N final
/// results, and the periods an employer fund covered left out of the service the amount is for (entitlement still judged on the whole service).
/// <para><b>Every policy, table and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>, tables <c>test.*</c>, schemes <c>test_*</c>); none stands for
/// any law (AS-4). The TEST policy: minimum 12 months, a part year of more than 6 months counts, one wage per counted year, cap 500,000, rounded to 1.</para>
/// </summary>
public sealed class GratuityFundUnitTests
{
    private static readonly DateOnly Start = new(2020, 3, 15);
    private static readonly string[] WageFlag = ["test_gratuity_wage"];
    private static readonly string[] FundSchemes = ["test_pf"];
    private static readonly string[] Pension = ["pension"];
    private static readonly string[] ProvidentFund = ["provident_fund"];

    private static GratuityRule Rule(GratuityWage? wage = null, GratuityFundExclusion? fund = null) => new(
        new GratuityEntitlement("service", 12, [], false),
        new GratuityService("threshold", 6, "more_than") { ExcludeFundPeriods = fund },
        wage ?? new GratuityWage("compensation", WageFlag, [], null, null),
        new GratuityAmountRule("formula", "$wage", null),
        new GratuityCap("table", "test.gratuity_cap"),
        1m,
        "half_up");

    private static readonly SnapshotTable Cap = new("test.gratuity_cap", Guid.CreateVersion7(), new DateOnly(2020, 1, 1), "ceiling", [new SnapshotTableRow(1, null, null, 500_000m, null, null)]);

    private static GratuityWagePart Part(string label, DateOnly on, string code, decimal amount, string kind = "earning") => new(label, on, code, kind, WageFlag, amount);

    private static GratuityFrozen Frozen(DateOnly asOf, GratuityRule rule, IReadOnlyList<GratuityWagePart>? parts = null, int periods = 0, IReadOnlyList<GratuityCover>? cover = null) =>
        new(asOf, Start, asOf, null, "test_gratuity", Guid.CreateVersion7(), rule, null, "PKR", parts ?? [new("compensation", asOf, "BASIC", "earning", WageFlag, 60_000m)], periods, [Cap], null, null)
        {
            FundCover = cover,
        };

    [Fact]
    public void FR_HRM_PAY_26_G6_the_wage_is_the_highest_of_the_last_final_results()
    {
        // TEST ONLY piece-rate pay of the last three final results: April 55,000; May 70,000 + 5,000 - 3,000 deducted = 72,000; June 61,000. The highest is 72,000.
        // On 15 Sep 2024 (4 years 6 months 1 day: 5 counted years): 5 x 72,000 = 360,000 (the average 62,666.67 would give 313,333).
        var parts = new[]
        {
            Part("period 2024/10", new DateOnly(2024, 4, 30), "PIECE", 55_000m),
            Part("period 2024/11", new DateOnly(2024, 5, 31), "PIECE", 70_000m),
            Part("period 2024/11", new DateOnly(2024, 5, 31), "PIECE_BONUS", 5_000m),
            Part("period 2024/11", new DateOnly(2024, 5, 31), "ADVANCE", 3_000m, "deduction"),
            Part("period 2024/12", new DateOnly(2024, 6, 30), "PIECE", 61_000m),
        };
        var highest = Rule(new GratuityWage(GratuityPolicy.HighestOfLastN, WageFlag, [], 3, GratuityPolicy.IncompleteHistory));
        var outcome = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), highest, parts, 3));
        Assert.Equal((GratuityAmount.Calculated, 72_000m, 5m, 360_000m), (outcome.Status, outcome.Wage, outcome.CountedYears, outcome.Amount));
        Assert.Contains(outcome.Steps, s => s.Contains("the highest of the last 3 final results", StringComparison.Ordinal) && s.EndsWith(": 72000 (period 2024/11)", StringComparison.Ordinal));
        var average = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), Rule(new GratuityWage(GratuityPolicy.Results, WageFlag, [], 3, GratuityPolicy.IncompleteHistory)), parts, 3));
        Assert.Equal(313_333m, average.Amount);

        // A shorter history: incomplete as the policy says, or the highest of those found.
        var two = parts.Where(p => p.On.Month != 6).ToArray();
        Assert.Equal(GratuityCalculation.WageHistoryShort, GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), highest, two, 2)).ReasonKey);
        var available = Rule(new GratuityWage(GratuityPolicy.HighestOfLastN, WageFlag, [], 3, GratuityPolicy.AverageAvailable));
        Assert.Equal(72_000m, GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), available, two, 2)).Wage);
        Assert.Equal(GratuityCalculation.NoWage, GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), available, [], 0)).ReasonKey);
    }

    [Fact]
    public void FR_HRM_PAY_26_G7_periods_covered_by_an_employer_fund_earn_no_gratuity_and_entitlement_is_judged_on_the_whole_service()
    {
        var fund = new GratuityFundExclusion(FundSchemes, []);

        // TEST ONLY: a provident fund from 15 Mar 2022 to the end. On 15 Sep 2024 the uncovered service is 15 Mar 2020 to 14 Mar 2022: 2 years: 2 x 60,000 = 120,000.
        var joined = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), Rule(fund: fund), cover: [new GratuityCover("test_pf", new DateOnly(2022, 3, 15), null)]));
        Assert.Equal((GratuityAmount.Calculated, 2m, 120_000m), (joined.Status, joined.CountedYears, joined.Amount));
        Assert.Equal((4, 6, 1), (joined.Service!.Years, joined.Service.Months, joined.Service.Days)); // the whole service is still shown
        Assert.Contains(joined.Steps, s => s.Contains("test_pf 2022-03-15 to 2024-09-15", StringComparison.Ordinal) && s.Contains("2 years 0 months 0 days", StringComparison.Ordinal));

        // A fund for calendar 2021 only: uncovered 15 Mar 2020 to 31 Dec 2020 (9 months 17 days) and 1 Jan 2022 to 15 Sep 2024 (2 years 8 months 15 days): 3 years
        // 5 months and 32 days (days are never made into months, R-496): 3 counted years, 180,000.
        var middle = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), Rule(fund: fund), cover: [new GratuityCover("test_pf", new DateOnly(2021, 1, 1), new DateOnly(2022, 1, 1))]));
        Assert.Equal((3m, 180_000m), (middle.CountedYears, middle.Amount));

        // Every day covered: not entitled, zero, with its reason; without the exclusion the same cover changes nothing.
        var covered = GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), Rule(fund: fund), cover: [new GratuityCover("test_pf", Start.AddDays(-10), null)]));
        Assert.Equal((GratuityAmount.NotEntitled, 0m, GratuityCalculation.FundCovered), (covered.Status, covered.Amount, covered.ReasonKey));
        Assert.Equal(300_000m, GratuityCalculation.Calculate(Frozen(new DateOnly(2024, 9, 15), Rule(), cover: null)).Amount);

        // Entitlement on the whole service: 14 months served (above the 12-month minimum) though only 2 months 17 days uncovered: entitled, no counted year, zero.
        var short_ = GratuityCalculation.Calculate(Frozen(new DateOnly(2021, 5, 31), Rule(fund: fund), cover: [new GratuityCover("test_pf", new DateOnly(2020, 6, 1), null)]));
        Assert.Equal((GratuityAmount.Calculated, 0m, 0m), (short_.Status, short_.CountedYears, short_.Amount));
    }

    [Fact]
    public void FR_HRM_PAY_26_G7_overlapping_and_outside_spans_are_counted_once()
    {
        // Two schemes overlapping (Jan 2021 to Jun 2021 and Apr 2021 to Dec 2021) and one wholly outside the service: covered once, 1 Jan 2021 to 31 Dec 2021.
        var (uncovered, spans) = GratuityCalculation.Uncovered(Start, new DateOnly(2022, 3, 14),
        [
            new GratuityCover("test_a", new DateOnly(2021, 1, 1), new DateOnly(2021, 7, 1)),
            new GratuityCover("test_b", new DateOnly(2021, 4, 1), new DateOnly(2022, 1, 1)),
            new GratuityCover("test_c", new DateOnly(2010, 1, 1), new DateOnly(2011, 1, 1)),
        ]);
        Assert.Equal(2, spans.Count);
        // 15 Mar 2020 to 31 Dec 2020: 9 months 17 days; 1 Jan 2022 to 14 Mar 2022: 2 months 14 days: 11 months 31 days.
        Assert.Equal((0, 11, 31), (uncovered.Years, uncovered.Months, uncovered.Days));
        Assert.Equal(new DateOnly(2021, 1, 1).DayNumber - Start.DayNumber + (new DateOnly(2022, 3, 15).DayNumber - new DateOnly(2022, 1, 1).DayNumber), uncovered.TotalDays);
    }

    [Fact]
    public void FR_HRM_POL_04_G6_G7_the_new_gratuity_parameters_are_checked_and_optional()
    {
        var catalog = new PolicyTypeCatalog([new PolicyTypeSource(PolicyServices.TypeManifest)], [new GratuityCheck()]);
        var type = catalog.Find(GratuityPolicy.PolicyType)!;
        static JsonElement P(object service, object wage) => JsonSerializer.SerializeToElement(new
        {
            entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Array.Empty<string>() },
            service,
            wage,
            amount = new { method = "formula", formula = "$wage" },
            cap = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
        });
        var service = new { partYear = "whole_years", excludeFundPeriods = new { schemes = FundSchemes, purposes = ProvidentFund } };
        var wage = new { source = "highest_of_last_n", include = WageFlag, periods = 12, shortHistory = "average_available" };
        var good = P(service, wage);
        Assert.Empty(catalog.Check(type, good));
        var read = GratuityPolicy.Read(good);
        Assert.Equal(GratuityPolicy.HighestOfLastN, read.Wage!.Source);
        Assert.Equal(["test_pf"], read.Service!.ExcludeFundPeriods!.Schemes);
        Assert.Equal(["provident_fund"], read.Service.ExcludeFundPeriods.Purposes);

        Assert.Contains(GratuityPolicy.FundPeriods, catalog.Check(type, P(new { partYear = "whole_years", excludeFundPeriods = new { } }, wage))["service.excludeFundPeriods"]);
        Assert.Contains(GratuityPolicy.Fields, catalog.Check(type, P(service, new { source = "highest_of_last_n", include = WageFlag }))["wage.periods"]);
        Assert.NotEmpty(catalog.Check(type, P(new { partYear = "whole_years", excludeFundPeriods = new { purposes = Pension } }, wage)));
        Assert.Null(GratuityPolicy.Read(P(new { partYear = "whole_years" }, wage)).Service!.ExcludeFundPeriods);
    }
}
