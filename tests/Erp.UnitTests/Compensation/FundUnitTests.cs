using System.Text.Json;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>
/// Pure rules of the provident fund and the liability accrual (slice S1.44b Build items 5 to 7; FR-HRM-CMP-04, CMP-07, FR-XM-05): statements, the profit allocation by a rate the caller enters,
/// the withdrawal check, the accrual step and the journal fact. Decimal only; <b>every rate and amount here is a FICTIONAL test value</b> (AS-4): no rule of any law or fund is built in.
/// </summary>
public sealed class FundUnitTests
{
    private static readonly DateOnly D1 = new(2031, 1, 31);
    private static readonly DateOnly D2 = new(2031, 2, 28);
    private static readonly DateOnly D3 = new(2031, 3, 31);

    private static FundEntryView E(DateOnly d, string kind, decimal amount) => new(Guid.NewGuid(), d, kind, amount, null);

    [Fact]
    public void FR_HRM_CMP_04_a_statement_closes_at_opening_plus_the_entries_of_its_range_and_totals_each_kind()
    {
        FundEntryView[] entries = [E(D1, FundRules.KindEmployee, 1000m), E(D1, FundRules.KindEmployer, 1000m), E(D2, FundRules.KindEmployee, 1000m), E(D2, FundRules.KindEmployer, 1000m), E(D3, FundRules.KindProfit, 40.5m), E(D3, FundRules.KindWithdrawal, -500m)];
        var s = FundRules.Statement(entries, D2, D3);
        Assert.Equal(2000m, s.Opening);
        Assert.Equal(4, s.Entries.Count);
        Assert.Equal(2000m + 1000m + 1000m + 40.5m - 500m, s.Closing);
        Assert.Equal(s.Opening + s.Entries.Sum(e => e.Amount), s.Closing);
        Assert.Equal([FundRules.KindEmployee, FundRules.KindEmployer, FundRules.KindProfit, FundRules.KindWithdrawal], s.Totals.Select(t => t.Kind));
        Assert.Equal(-500m, s.Totals.Single(t => t.Kind == FundRules.KindWithdrawal).Amount);
        Assert.Equal(2000m, FundRules.BalanceOn(entries, D1));
    }

    [Fact]
    public void FR_HRM_CMP_04_a_statement_of_an_empty_account_is_zero_and_a_range_before_any_entry_has_no_lines()
    {
        var empty = FundRules.Statement([], D1, D3);
        Assert.Equal((0m, 0m, 0), (empty.Opening, empty.Closing, empty.Entries.Count));
        var before = FundRules.Statement([E(D3, FundRules.KindEmployee, 10m)], D1, D2);
        Assert.Equal((0m, 0m), (before.Opening, before.Closing));
    }

    [Fact]
    public void FR_HRM_CMP_04_the_profit_allocation_is_the_entered_rate_of_each_balance_rounded_to_four_places_and_gives_nothing_to_an_empty_account()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var c = Guid.CreateVersion7();
        var (shares, problem) = FundRules.Allocate(2.5m, [new FundBalanceView(a, Guid.Empty, 10_000m), new FundBalanceView(b, Guid.Empty, 333.3333m), new FundBalanceView(c, Guid.Empty, 0m)]);
        Assert.Null(problem);
        // By hand (TEST ONLY rate 2.5%): 10,000 -> 250; 333.3333 -> 8.3333325 -> 8.3333; the empty account gets none.
        Assert.Equal([250m, 8.3333m], shares.OrderByDescending(s => s.Amount).Select(s => s.Amount));
        Assert.DoesNotContain(shares, s => s.AccountId == c);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100.01)]
    public void FR_HRM_CMP_04_a_rate_of_zero_below_zero_or_above_one_hundred_percent_is_refused_and_no_rate_is_ever_defaulted(double rate)
    {
        var (shares, problem) = FundRules.Allocate((decimal)rate, [new FundBalanceView(Guid.NewGuid(), Guid.Empty, 100m)]);
        Assert.Equal(FundRules.RateInvalid, problem);
        Assert.Empty(shares);
    }

    [Fact]
    public void FR_HRM_CMP_04_a_withdrawal_is_an_amount_above_zero_the_balance_covers_from_an_open_account()
    {
        Assert.Null(FundRules.CheckWithdrawal(500m, 500m, accountActive: true));
        Assert.Equal(FundRules.ExceedsBalance, FundRules.CheckWithdrawal(500.0001m, 500m, accountActive: true));
        Assert.Equal(FundRules.AmountInvalid, FundRules.CheckWithdrawal(0m, 500m, accountActive: true));
        Assert.Equal(FundRules.AmountInvalid, FundRules.CheckWithdrawal(1.00001m, 500m, accountActive: true));
        Assert.Equal(FundRules.NotActive, FundRules.CheckWithdrawal(1m, 500m, accountActive: false));
    }

    [Theory]
    [InlineData("employee_contribution", 1)]
    [InlineData("employer_contribution", 1)]
    [InlineData("profit", 1)]
    [InlineData("withdrawal", -1)]
    [InlineData("payout", -1)]
    [InlineData("adjustment", 0)]
    public void FR_HRM_CMP_04_every_kind_has_the_sign_the_database_rule_expects(string kind, int sign) => Assert.Equal(sign, FundRules.SignOf(kind));

    [Theory]
    [InlineData(1000, 0, null, true, LiabilityStep.Add, 1000)]
    [InlineData(1200, 1000, 1000, true, LiabilityStep.Correct, 1200)]
    [InlineData(1000, 1000, 1000, true, LiabilityStep.Skip, 0)]
    [InlineData(900, 1500, 1000, false, LiabilityStep.Skip, 0)]
    [InlineData(1500, 1000, null, true, LiabilityStep.Add, 500)]
    [InlineData(0, 800, null, true, LiabilityStep.Add, -800)]
    [InlineData(0, 0, null, true, LiabilityStep.Skip, 0)]
    [InlineData(1500, 1000, null, false, LiabilityStep.Skip, 0)] // an older period with no row is not measured against later periods (review M2)
    public void FR_HRM_CMP_07_the_accrual_step_leaves_the_balance_at_the_liability_and_only_the_newest_period_is_corrected(int liability, int chain, int? live, bool newest, LiabilityStep step, int movement)
    {
        var (s, m) = LiabilityRules.Plan((decimal)liability, (decimal)chain, live is null ? null : (decimal)live, newest);
        Assert.Equal((step, (decimal)movement), (s, m));
    }

    [Fact]
    public void FR_HRM_CMP_07_a_correction_writes_a_reversal_and_a_row_whose_balance_is_the_new_liability_whatever_came_before()
    {
        // Chain: period 1 accrued 1000 (balance 1000), period 2 accrued +500 (balance 1500, live movement 500). Period 2 is recalculated to a liability of 1300.
        var (step, movement) = LiabilityRules.Plan(1300m, 1500m, 500m, periodIsNewest: true);
        Assert.Equal(LiabilityStep.Correct, step);
        var afterReversal = 1500m - 500m;
        Assert.Equal(1300m, afterReversal + movement);
    }

    [Fact]
    public void FR_HRM_CMP_07_FR_XM_27_the_journal_fact_of_a_liability_period_names_the_period_and_the_kinds_never_an_employee()
    {
        var period = Guid.CreateVersion7();
        var batch = Guid.CreateVersion7();
        var payload = JsonSerializer.SerializeToElement(new
        {
            companyId = Guid.CreateVersion7(), payPeriodId = period, batchId = batch, periodEnd = "2031-03-31", taxYear = 2031, periodNo = 9, currencyCode = "PKR",
            byKind = new[] { new { kind = "gratuity", movement = 1234.5m }, new { kind = "leave_encashment", movement = 0m } },
        });
        var draft = JournalFactRules.FromLiabilityAccrued(payload)!;
        Assert.Equal((new DateOnly(2031, 3, 31), "PKR"), (draft.Date, draft.Currency));
        Assert.Equal(("hrm.liability_accrual", batch, "LIAB-2031-09-" + batch.ToString("N")[..6]), (draft.SourceType, draft.SourceId, draft.Reference)); // every accrual batch is its own event (review H2)
        var fact = Assert.Single(draft.Facts);
        Assert.Equal(("liability", "gratuity", 1234.5m), (fact.Kind, fact.Key, fact.Amount));
        Assert.Null(JournalFactRules.FromLiabilityAccrued(JsonSerializer.SerializeToElement(new { payPeriodId = period })));
    }

    [Fact]
    public void FR_HRM_CMP_04_FR_HRM_CMP_06_FR_HRM_CMP_07_the_fund_permissions_are_declared_and_described_in_both_languages_and_every_text_is_translated()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Compensation/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "comp.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "comp.ur.json")))!;
        var declared = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        foreach (var code in FundPermissions.HandWritten)
        {
            Assert.True(en.ContainsKey("permissions." + code) && ur.ContainsKey("permissions." + code), code);
            Assert.Contains("\"" + code + "\"", declared, StringComparison.Ordinal);
        }

        foreach (var key in en.Keys.Where(k => k.StartsWith("errors.hrm.fund.", StringComparison.Ordinal) || k.StartsWith("errors.hrm.liability.", StringComparison.Ordinal) || k.StartsWith("hrm.fund.", StringComparison.Ordinal)))
        {
            Assert.False(string.IsNullOrWhiteSpace(ur[key]), key);
        }

        foreach (var key in new[] { FundRules.RateInvalid, FundRules.AmountInvalid, FundRules.ExceedsBalance, FundRules.NotActive })
        {
            Assert.True(en.ContainsKey(key), key);
        }
    }

    [Fact]
    public void FR_HRM_CMP_04_FR_HRM_CMP_07_AS_4_no_rate_limit_or_formula_is_in_the_fund_or_liability_code()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        // The accrual and the fund hold no number of any law: the amounts come from calculators, policies and what the customer enters. A literal rate in the services would show here.
        foreach (var file in new[] { "FundService.cs", "FundEntryHandler.cs", "ProvidentFundPosting.cs", "LiabilityService.cs", "RewardsService.cs" })
        {
            var text = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Compensation", file));
            Assert.DoesNotMatch(@"\*\s*0?\.\d+m\b", text);
            Assert.DoesNotContain("defaultRate", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
