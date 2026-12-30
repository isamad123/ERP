using System.Text.Json;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Performance;

namespace Erp.UnitTests.Compensation;

/// <summary>G8 (CR-236): the yearly limit of a benefit plan, how a claim is paid and booked, and the ratings a round of raises can name (FR-HRM-CMP-05, FR-HRM-CMP-02, FR-XM-27). TEST amounts only.</summary>
public sealed class BenefitClaimUnitTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData("""{"yearlyLimit":"50000","limitYearStartMonth":7}""", null)]
    [InlineData("""{"yearlyLimit":50000.25,"limitYearStartMonth":1}""", null)]
    [InlineData("""{"levels":["single","family"],"yearlyLimits":{"family":"90000"},"limitYearStartMonth":7}""", null)]
    [InlineData("""{"limitYearStartMonth":7}""", null)]
    [InlineData("""{"yearlyLimit":"50000"}""", BenefitLimits.LimitYearMissing)] // no year is ever assumed
    [InlineData("""{"levels":["family"],"yearlyLimits":{"family":"1"}}""", BenefitLimits.LimitYearMissing)]
    [InlineData("""{"yearlyLimit":"0","limitYearStartMonth":7}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimit":"-5","limitYearStartMonth":7}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimit":"1,000","limitYearStartMonth":7}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimit":"1.23456","limitYearStartMonth":7}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimit":"5","limitYearStartMonth":13}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimit":"5","limitYearStartMonth":"July"}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"yearlyLimits":["family"],"limitYearStartMonth":7}""", BenefitLimits.LimitInvalid)]
    [InlineData("""{"levels":["single"],"yearlyLimits":{"family":"5"},"limitYearStartMonth":7}""", BenefitLimits.LimitLevelUnknown)]
    public void FR_HRM_CMP_05_a_yearly_limit_is_an_amount_with_the_month_its_year_starts_in(string coverage, string? expected) =>
        Assert.Equal(expected, BenefitRules.CheckCoverage(Json(coverage)));

    [Fact]
    public void FR_HRM_CMP_05_the_limit_counts_the_approved_claims_of_the_benefit_year_a_day_lies_in()
    {
        var plan = Json("""{"yearlyLimit":"50000","limitYearStartMonth":7}""");
        (DateOnly, decimal)[] approved =
        [
            (new(2031, 6, 30), 30_000m), // the last day of the year before
            (new(2031, 7, 1), 12_000.25m), (new(2032, 6, 30), 20_000m),
            (new(2032, 7, 1), 9_000m), // the first day of the next one
        ];
        var limit = BenefitLimits.On(plan, null, new(2032, 2, 29), approved)!;
        Assert.Equal(new BenefitYearLimit(50_000m, 32_000.25m, new(2031, 7, 1), new(2032, 7, 1)), limit);
        Assert.Equal(17_999.75m, limit.Left);
        Assert.Equal(20_000m, BenefitLimits.On(plan, null, new(2031, 6, 30), approved)!.Left);
        Assert.Equal(41_000m, BenefitLimits.On(plan, null, new(2032, 7, 1), approved)!.Left);

        // A limit that was lowered below what is approved already leaves nothing, never less than nothing.
        Assert.Equal(0m, BenefitLimits.On(Json("""{"yearlyLimit":"1000","limitYearStartMonth":7}"""), null, new(2031, 8, 1), approved)!.Left);
        Assert.Null(BenefitLimits.On(Json("""{"dependentsAllowed":true}"""), null, new(2031, 8, 1), approved));
    }

    [Fact]
    public void FR_HRM_CMP_05_the_limit_of_a_level_goes_before_the_general_one()
    {
        var plan = Json("""{"levels":["single","family"],"yearlyLimit":"100","yearlyLimits":{"family":"300"},"limitYearStartMonth":1}""");
        Assert.Equal(300m, BenefitLimits.LimitOf(plan, "family"));
        Assert.Equal(100m, BenefitLimits.LimitOf(plan, "single"));
        Assert.Equal(100m, BenefitLimits.LimitOf(plan, null));
        Assert.Null(BenefitLimits.LimitOf(Json("""{"levels":["family"],"yearlyLimits":{"family":"300"},"limitYearStartMonth":1}"""), "single"));
    }

    [Theory]
    [InlineData("approved", "payroll", "pending", 100)]
    [InlineData("approved", "payment_run", "failed", 100)] // a payment that failed is made again
    [InlineData("approved", "outside", "none", 0)]
    [InlineData("approved", null, "none", 0)] // decided before G8
    [InlineData("submitted", "payroll", "none", 0)]
    [InlineData("paid", "payroll", "paid", 0)]
    [InlineData("rejected", "payroll", "none", 0)]
    public void FR_HRM_CMP_05_FR_XM_27_a_claim_pays_its_approved_amount_once_and_only_when_the_company_pays(string status, string? way, string payment, int expected) =>
        Assert.Equal(expected, BenefitClaimPayment.StillPays(status, way, payment, 100m));

    [Fact]
    public void FR_HRM_CMP_05_a_refusal_and_less_than_claimed_need_a_reason()
    {
        Assert.True(BenefitRules.NeedsReason("reject", 100m, null));
        Assert.True(BenefitRules.NeedsReason("approve", 100m, 99.99m));
        Assert.False(BenefitRules.NeedsReason("approve", 100m, 100m));
    }

    [Fact]
    public void FR_HRM_CMP_05_R3545_an_amount_is_payable_when_its_currency_has_a_coin_for_it()
    {
        Assert.True(BenefitRules.Payable(10.55m, 2));
        Assert.True(BenefitRules.Payable(10.500m, 1));
        Assert.False(BenefitRules.Payable(10.555m, 2));
        Assert.False(BenefitRules.Payable(10.5m, 0));
        Assert.False(BenefitRules.Payable(0.00001m, 6)); // amounts are kept with four places
    }

    [Fact]
    public void FR_XM_27_FR_HRM_CMP_05_an_approved_claim_is_one_journal_fact_under_its_plan_and_names_nobody()
    {
        var (claim, company) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var draft = JournalFactRules.FromBenefitClaimApproved(JsonSerializer.SerializeToElement(new
        {
            claimId = claim, claimNo = BenefitRules.ClaimNo(claim), companyId = company, currencyCode = "PKR", planCode = "OPD", amount = 1_234.5m, date = "2031-10-14",
        }))!;
        var fact = Assert.Single(draft.Facts);
        Assert.Equal(("benefit_claim", "OPD", 1_234.5m, (string?)null, BenefitRules.ClaimNo(claim)), (fact.Kind, fact.Key, fact.Amount, fact.Allocation, fact.Memo));
        Assert.Equal(("hrm.benefit_claim.approved", claim, company, "PKR", new DateOnly(2031, 10, 14)), (draft.SourceType, draft.SourceId, draft.CompanyId, draft.Currency, draft.Date));
        Assert.Null(JournalFactRules.FromBenefitClaimApproved(JsonSerializer.SerializeToElement(new { claimId = claim, companyId = company, currencyCode = "PKR", date = "2031-10-14" }))); // no plan: never guessed
    }

    [Fact]
    public void FR_HRM_CMP_02_FR_HRM_PRF_09_the_ratings_offered_are_exactly_those_a_review_can_give()
    {
        var scale = new FormScale("five", new Dictionary<string, string>(), 1, 5);
        var offered = ReviewRules.Ratings(scale);
        Assert.Equal("1 2 3 4 5", string.Join(' ', offered));
        Assert.All(Enumerable.Range(0, 80).Select(n => n / 10m), score => Assert.Contains(ReviewRules.FinalRating(score, scale), offered));
        Assert.Empty(ReviewRules.Ratings(null));
    }
}
