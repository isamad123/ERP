using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Slice S1.54 part d, gap G10 (CR-126 S1.54d detail b; FR-HRM-PAY-20, -21) as pure rules: a company-level fund's liability on a base the company's finance enters, its
/// threshold and ceiling, the shares by region from an allocation table, who is eligible and the distribution. Never an employee deduction.
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, regions <c>TA</c>/<c>TB</c>); none stands for any law (AS-4).</para>
/// </summary>
public sealed class CompanyFundUnitTests
{
    private static readonly DateOnly On = new(2027, 6, 30);

    private static SnapshotTable Rate(string code, decimal rate) => new(code, Guid.CreateVersion7(), On, "rate", [new SnapshotTableRow(1, null, null, null, rate, null)]);

    private static SnapshotTable Ceiling(string code, decimal amount) => new(code, Guid.CreateVersion7(), On, "ceiling", [new SnapshotTableRow(1, null, null, amount, null, null)]);

    private static SnapshotTable Allocation(params (string Region, decimal Share)[] rows) =>
        new("test.fund_allocation", Guid.CreateVersion7(), On, "rate", [.. rows.Select((r, i) => new SnapshotTableRow(i + 1, null, null, null, r.Share, r.Region))]);

    private static CompanyFundPolicy Policy(CompanyFundThreshold? threshold = null, string? ceiling = null, string? allocation = null, CompanyFundWorkers? workers = null, CompanyFundDistribution? distribution = null) =>
        new(["test_profit"], CompanyFundPolicy.PeriodEnd, "test.fund_rate", threshold, ceiling, allocation, workers, distribution, 1m, "half_up");

    private static Dictionary<string, SnapshotTable> Tables(params SnapshotTable[] tables) => tables.ToDictionary(t => t.Code, StringComparer.Ordinal);

    private static readonly Guid A = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("00000000-0000-7000-8000-000000000002");
    private static readonly Guid C = Guid.Parse("00000000-0000-7000-8000-000000000003");
    private static readonly Guid D = Guid.Parse("00000000-0000-7000-8000-000000000004");

    [Fact]
    public void FR_HRM_PAY_20_G10_the_liability_shares_eligible_workers_and_distribution_of_a_year_by_hand()
    {
        // TEST ONLY: base 10,000,000, rate 0.05: 500,000. Shares TA 0.6 and TB 0.4: 300,000 and 200,000. Four people: A, B, C eligible (365 days, wages under the
        // limit); D leaves the rule. Equal distribution capped at 150,000 each: 150,000 x 3 = 450,000 distributed, 50,000 undistributed.
        var workers = new CompanyFundWorkers(null, ["test_wage"], new CompanyFundWageLimit("test.fund_wage_limit", CompanyFundRules.MonthlyAverage), 90);
        var policy = Policy(allocation: "test.fund_allocation", workers: workers, distribution: new CompanyFundDistribution(CompanyFundRules.Equal, "test.fund_cap"));
        var people = new List<CompanyFundPerson>
        {
            new(A, "TA", 365, 360_000m, 12, true),
            new(B, "TA", 365, 360_000m, 12, true),
            new(C, "TB", 365, 360_000m, 12, true),
            new(D, "TB", 365, 360_000m, 12, false),
        };
        var outcome = CompanyFundRules.Calculate(policy, "test_fund", 10_000_000m,
            Tables(Rate("test.fund_rate", 0.05m), Allocation(("TA", 0.6m), ("TB", 0.4m)), Ceiling("test.fund_wage_limit", 40_000m), Ceiling("test.fund_cap", 150_000m)), people);
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(500_000m, outcome.Liability);
        Assert.Equal([new CompanyFundShare("TA", 0.6m, 300_000m), new CompanyFundShare("TB", 0.4m, 200_000m)], outcome.Shares);
        Assert.Equal(450_000m, outcome.Distributed);
        Assert.Equal(50_000m, outcome.Undistributed);
        Assert.Equal([150_000m, 150_000m, 150_000m], outcome.People.Where(p => p.Eligible).Select(p => p.Share!.Value));
        Assert.Equal(CompanyFundRules.ReasonRule, outcome.People.Single(p => p.EmploymentId == D).Reason);
        Assert.Null(outcome.People.Single(p => p.EmploymentId == D).Share);
        Assert.Contains(outcome.Steps, s => s.StartsWith("liability: 0.05 x 10000000 = 500000", StringComparison.Ordinal));
        Assert.Contains(outcome.Steps, s => s.StartsWith("distribution equal, at most 150000 each: 450000", StringComparison.Ordinal) && s.Contains(" to 3 workers, 50000", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_PAY_20_G10_threshold_ceiling_and_a_loss_owe_nothing_more_than_the_tables_say()
    {
        var tables = Tables(Rate("test.fund_rate", 0.02m), Ceiling("test.fund_threshold", 500_000m), Ceiling("test.fund_ceiling", 100_000m));

        // Below the threshold nothing is due; at it, only "at most" owes nothing.
        var below = Policy(new CompanyFundThreshold("test.fund_threshold", CompanyFundRules.Below));
        Assert.Equal(0m, CompanyFundRules.Calculate(below, "f", 400_000m, tables, []).Liability);
        Assert.Equal(10_000m, CompanyFundRules.Calculate(below, "f", 500_000m, tables, []).Liability);
        Assert.Equal(0m, CompanyFundRules.Calculate(Policy(new CompanyFundThreshold("test.fund_threshold", CompanyFundRules.AtMost)), "f", 500_000m, tables, []).Liability);

        // Above it: 2% of 9,000,000 = 180,000, capped by the ceiling table at 100,000. A loss (negative base) owes nothing.
        Assert.Equal(100_000m, CompanyFundRules.Calculate(Policy(below.Threshold, "test.fund_ceiling"), "f", 9_000_000m, tables, []).Liability);
        Assert.Equal(0m, CompanyFundRules.Calculate(Policy(), "f", -1_000_000m, tables, []).Liability);

        // An admin's new rate table version (0.03) changes the next approval: 3% of 1,000,000 = 30,000.
        Assert.Equal(30_000m, CompanyFundRules.Calculate(Policy(), "f", 1_000_000m, Tables(Rate("test.fund_rate", 0.03m)), []).Liability);
    }

    [Fact]
    public void FR_HRM_PAY_20_G10_who_is_eligible_and_a_distribution_by_wages_with_its_rounding()
    {
        // TEST ONLY: minimum service 180 days; wage limit 30,000 a month on the monthly average (or 360,000 a year on the annual basis).
        var people = new List<CompanyFundPerson>
        {
            new(A, null, 365, 240_000m, 12, true), // 20,000 a month
            new(B, null, 365, 120_000m, 12, true), // 10,000 a month
            new(C, null, 100, 100_000m, 4, true), // too short
            new(D, null, 365, 372_000m, 12, true), // 31,000 a month: above the limit
        };
        var monthly = new CompanyFundWorkers(null, ["test_wage"], new CompanyFundWageLimit("test.limit", CompanyFundRules.MonthlyAverage), 180);
        var tables = Tables(Rate("test.fund_rate", 0.1m), Ceiling("test.limit", 30_000m));
        var outcome = CompanyFundRules.Calculate(Policy(workers: monthly, distribution: new CompanyFundDistribution(CompanyFundRules.ByWages, null)), "f", 1_000_000m, tables, people);
        Assert.Equal(CompanyFundRules.ReasonService, outcome.People.Single(p => p.EmploymentId == C).Reason);
        Assert.Equal(CompanyFundRules.ReasonWageLimit, outcome.People.Single(p => p.EmploymentId == D).Reason);

        // 100,000 by wages 240,000 : 120,000: 66,666.67 rounds to 66,667 and 33,333.33 to 33,333: exactly the liability, nothing left.
        Assert.Equal(66_667m, outcome.People.Single(p => p.EmploymentId == A).Share);
        Assert.Equal(33_333m, outcome.People.Single(p => p.EmploymentId == B).Share);
        Assert.Equal(100_000m, outcome.Distributed);
        Assert.Equal(0m, outcome.Undistributed);

        // On the annual basis with a limit table of 360,000, D (372,000) is still above it; by service days A and B share 50:50.
        var annual = monthly with { WageLimit = new CompanyFundWageLimit("test.limit", CompanyFundRules.Annual) };
        var byDays = CompanyFundRules.Calculate(Policy(workers: annual, distribution: new CompanyFundDistribution(CompanyFundRules.ByServiceDays, null)), "f", 1_000_000m,
            Tables(Rate("test.fund_rate", 0.1m), Ceiling("test.limit", 360_000m)), people);
        Assert.Equal(CompanyFundRules.ReasonWageLimit, byDays.People.Single(p => p.EmploymentId == D).Reason);
        Assert.Equal([50_000m, 50_000m], byDays.People.Where(p => p.Eligible).Select(p => p.Share!.Value));

        // Three equal shares of 100 rounded up would give 101: the largest gives one unit back, so the shares never pass the liability.
        var three = new List<CompanyFundPerson> { new(A, null, 365, 1m, 12, true), new(B, null, 365, 1m, 12, true), new(C, null, 365, 1m, 12, true) };
        var thirds = CompanyFundRules.Calculate(Policy(workers: monthly with { WageLimit = null, MinimumServiceDays = 0 }, distribution: new CompanyFundDistribution(CompanyFundRules.Equal, null)) with { RoundingMode = "up" },
            "f", 1_000m, Tables(Rate("test.fund_rate", 0.1m)), three);
        Assert.Equal(100m, thirds.Distributed);
        Assert.Equal(100m, thirds.People.Sum(p => p.Share!.Value));
    }

    [Fact]
    public void FR_HRM_PAY_21_G10_a_missing_or_wrong_table_and_shares_that_do_not_add_up_stop_the_calculation()
    {
        Assert.Equal(CompanyFundRules.TableMissing, CompanyFundRules.Calculate(Policy(), "f", 1m, Tables(), []).Problem);
        Assert.Equal(CompanyFundRules.TableKind, CompanyFundRules.Calculate(Policy(), "f", 1m, Tables(Ceiling("test.fund_rate", 1m)), []).Problem);
        var allocation = Policy(allocation: "test.fund_allocation");
        Assert.Equal(CompanyFundRules.AllocationNotWhole, CompanyFundRules.Calculate(allocation, "f", 1_000m, Tables(Rate("test.fund_rate", 0.1m), Allocation(("TA", 0.6m), ("TB", 0.3m))), []).Problem);
        Assert.Equal(CompanyFundRules.AllocationNotWhole, CompanyFundRules.Calculate(allocation, "f", 1_000m, Tables(Rate("test.fund_rate", 0.1m), Allocation(("TA", 0.5m), ("TA", 0.5m))), []).Problem);
        Assert.Equal(CompanyFundRules.TableKind, CompanyFundRules.Calculate(allocation, "f", 1_000m, Tables(Rate("test.fund_rate", 0.1m), Rate("test.fund_allocation", 1m)), []).Problem);

        // An admin's new allocation version (TA 0.5, TB 0.5) shares the next approval evenly; the last share takes the rounding rest (333 = 166.5 rounded twice).
        var even = CompanyFundRules.Calculate(allocation, "f", 3_330m, Tables(Rate("test.fund_rate", 0.1m), Allocation(("TA", 0.5m), ("TB", 0.5m))), []);
        Assert.Equal([167m, 166m], even.Shares.Select(s => s.Amount));
    }

    [Fact]
    public void FR_HRM_POL_04_G10_the_company_fund_type_has_no_default_and_its_check_names_each_wrong_field()
    {
        using var bad = JsonDocument.Parse("""{"baseKinds": ["a", "a"], "distribution": {"method": "equal"}, "rounding": {"unit": 0, "mode": "half_up"}}""");
        var errors = CompanyFundRules.Check(bad.RootElement);
        Assert.Equal([CompanyFundRules.DistributionNeedsWorkers], errors["distribution"]);
        Assert.Equal([CompanyFundRules.BaseKindRepeated], errors["baseKinds"]);
        Assert.Equal([CompanyFundRules.RoundingUnitNotPositive], errors["rounding.unit"]);
        using var rule = JsonDocument.Parse("""{"workers": {"rule": {"conditions": [{"attribute": "no_such", "operator": "in", "values": ["x"]}]}, "wageFlags": ["w"], "minimumServiceDays": 0}}""");
        Assert.True(CompanyFundRules.Check(rule.RootElement).ContainsKey("workers.rule"));

        using var good = JsonDocument.Parse("""
            {"baseKinds": ["test_profit", "test_income"], "tableDate": "period_start", "rateTable": "test.fund_rate", "threshold": {"table": "test.t", "comparison": "at_most"},
             "ceilingTable": "test.c", "allocationTable": "test.a", "workers": {"wageFlags": ["test_wage"], "wageLimit": {"table": "test.w", "basis": "annual"}, "minimumServiceDays": 90},
             "distribution": {"method": "wages", "capTable": "test.cap"}, "rounding": {"unit": 1, "mode": "half_even"}}
            """);
        Assert.Empty(CompanyFundRules.Check(good.RootElement));
        var policy = CompanyFundRules.Read(good.RootElement);
        Assert.Equal(["test.a", "test.c", "test.cap", "test.fund_rate", "test.t", "test.w"], policy.TableCodes());
        Assert.Equal(CompanyFundPolicy.PeriodStart, policy.TableDate);

        // Every key has an English and an Urdu text.
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        Assert.All([.. CompanyFundRules.Keys, .. CompanyFundPermissions.HandWritten.Select(p => "permissions." + p)], k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
    }

    [Fact]
    public void FR_HRM_PAY_20_G10_review_finding_7_no_regional_share_goes_below_zero_when_the_rounding_mode_rounds_up()
    {
        // TEST ONLY: a liability of 1 (rate 1 on a base of 1), rounding up to the unit, three regions 0.34, 0.33, 0.33. Rounded up, the first share is 1; the others
        // get what is left: 0 and 0, never -1; the shares still add up to the liability.
        var policy = Policy(allocation: "test.fund_allocation") with { RoundingMode = "up" };
        var outcome = CompanyFundRules.Calculate(policy, "f", 1m, Tables(Rate("test.fund_rate", 1m), Allocation(("TA", 0.34m), ("TB", 0.33m), ("TC", 0.33m))), []);
        Assert.True(outcome.Problem is null, string.Join("\n", outcome.Steps));
        Assert.Equal(1m, outcome.Liability);
        Assert.Equal([1m, 0m, 0m], outcome.Shares.Select(x => x.Amount));
        Assert.All(outcome.Shares, x => Assert.True(x.Amount >= 0m));
    }
}
