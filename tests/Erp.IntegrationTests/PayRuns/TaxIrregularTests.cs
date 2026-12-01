using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Irregular payments through the real payroll job and PostgreSQL (slice S1.36b Build item 7, FR-HRM-PAY-18): a bonus taxed at a separate rate and an award
/// averaged into the year, each in the month it is paid and correctly left out of later months; a kind the rule does not name leaves the employee incomplete.
/// <para><b>Every table, rule, kind and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>test_*</c>); no treatment here says how any law taxes any
/// payment (AS-4, R-002, R-235). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaxIrregularTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_HRM_PAY_18_a_separate_rate_bonus_and_an_averaged_award_are_taxed_in_their_month_and_left_out_of_later_months()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var rig = t.Rig;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, t.Periods[0].Start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, rig.Company, t.Periods[0].Start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, rig, slab, irregular: new
        {
            kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate }, new { kind = "test_award", treatment = "averaged" } },
            arrearsOfEarlierYear = new { treatment = "in_month" },
        });
        var bonus = await TaxTestSupport.IrregularComponentAsync(t, "test_bonus");
        var award = await TaxTestSupport.IrregularComponentAsync(t, "test_award");
        var gift = await TaxTestSupport.IrregularComponentAsync(t, "test_gift");
        var hired = t.Periods[0].Start.AddDays(-30);
        var (withBonus, withAward, withGift) = (await rig.HireAsync(hired), await rig.HireAsync(hired), await rig.HireAsync(hired));
        foreach (var e in new[] { withBonus, withAward, withGift })
        {
            await rig.PayAsync(e, t.Structure, hired, (t.Basic, 100_000m));
        }

        await TaxTestSupport.InputAsync(_h, t, withBonus, t.Periods[0], bonus, 120_000m);
        await TaxTestSupport.InputAsync(_h, t, withAward, t.Periods[0], award, 120_000m);
        await TaxTestSupport.InputAsync(_h, t, withGift, t.Periods[0], gift, 10_000m);
        var first = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);

        // The gift's kind is not in the rule: that employee is incomplete, never taxed as regular pay.
        var summary = await rig.SummaryAsync(first);
        Assert.Contains(TaxCalculation.IrregularKindUnmapped, summary.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, withGift));

        // By hand (TEST ONLY): bonus 120,000 x 10% = 12,000 apart + 1,200,000: 30,000 / 12 = 2,500: 14,500. Award: 1,320,000: 48,000 against 30,000:
        // 18,000 taken now + 2,500 = 20,500.
        Assert.Equal(14_500m, await TaxTestSupport.TaxOfAsync(_h, t, first, withBonus));
        Assert.Equal(20_500m, await TaxTestSupport.TaxOfAsync(_h, t, first, withAward));
        Assert.Equal(120_000m, await _h.ScalarAsync<decimal>("select separate_taxed_income from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, withBonus));
        Assert.Equal(12_000m, await _h.ScalarAsync<decimal>("select separate_tax from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, withBonus));
        Assert.Equal(220_000m, await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, withBonus));

        // Month 2: both back to 2,500 (the bonus stays out of the slab income and its tax out of the slab deductions; the award's extra was taken).
        var second = await TaxTestSupport.CalculateAsync(t, t.Periods[1]);
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, second, withBonus));
        Assert.Equal(2_500m, await TaxTestSupport.TaxOfAsync(_h, t, second, withAward));
    }
}
