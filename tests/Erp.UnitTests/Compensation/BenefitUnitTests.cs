using System.Text.Json;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>Pure benefit rules (slice S1.44a Build item 3, FR-HRM-CMP-05, FR-XM-32): coverage, dependants, premium timing and claim decisions; decimal only, no value built in.</summary>
public sealed class BenefitUnitTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData("{}", null)]
    [InlineData("{\"dependentsAllowed\":true,\"maxDependents\":3,\"levels\":[\"single\",\"family\"],\"customerKey\":42}", null)]
    [InlineData("[]", BenefitRules.CoverageInvalid)]
    [InlineData("{\"dependentsAllowed\":\"yes\"}", BenefitRules.CoverageInvalid)]
    [InlineData("{\"maxDependents\":-1}", BenefitRules.CoverageInvalid)]
    [InlineData("{\"maxDependents\":1.5}", BenefitRules.CoverageInvalid)]
    [InlineData("{\"levels\":[\"\"]}", BenefitRules.CoverageInvalid)]
    [InlineData("{\"levels\":\"single\"}", BenefitRules.CoverageInvalid)]
    public void FR_HRM_CMP_05_coverage_is_an_object_with_typed_known_keys_and_free_customer_keys(string coverage, string? expected) =>
        Assert.Equal(expected, BenefitRules.CheckCoverage(Json(coverage)));

    [Theory]
    [InlineData("{\"dependentsAllowed\":false}", "single", 0, null)]
    [InlineData("{\"dependentsAllowed\":false}", "single", 1, BenefitRules.DependentsNotAllowed)]
    [InlineData("{\"maxDependents\":2}", null, 2, null)]
    [InlineData("{\"maxDependents\":2}", null, 3, BenefitRules.TooManyDependents)]
    [InlineData("{\"levels\":[\"single\",\"family\"]}", "family", 0, null)]
    [InlineData("{\"levels\":[\"single\",\"family\"]}", "gold", 0, BenefitRules.LevelUnknown)]
    [InlineData("{\"levels\":[\"single\",\"family\"]}", null, 0, BenefitRules.LevelUnknown)]
    [InlineData("{\"levels\":[]}", null, 0, null)]
    public void FR_HRM_CMP_05_an_enrolment_is_checked_against_dependants_the_limit_and_the_levels_of_its_plan(string coverage, string? level, int dependants, string? expected) =>
        Assert.Equal(expected, BenefitRules.CheckEnrolment(Json(coverage), level, dependants));

    [Fact]
    public void FR_HRM_CMP_05_a_premium_is_due_for_the_period_whose_last_day_the_enrolment_is_in_force_and_never_twice()
    {
        var end = new DateOnly(2031, 3, 31);
        Assert.True(BenefitRules.PremiumDue(new DateOnly(2031, 1, 1), null, end));
        Assert.True(BenefitRules.PremiumDue(end, null, end)); // starts on the last day
        Assert.False(BenefitRules.PremiumDue(end.AddDays(1), null, end)); // starts after
        Assert.False(BenefitRules.PremiumDue(new DateOnly(2031, 1, 1), end, end)); // the end day is no longer covered
        Assert.True(BenefitRules.PremiumDue(new DateOnly(2031, 1, 1), end.AddDays(1), end));

        // A change from the 15th: the old row ends on it and the new one starts on it, so exactly one of them is in force on the last day.
        var change = new DateOnly(2031, 3, 15);
        Assert.Equal(1, new[] { BenefitRules.PremiumDue(new DateOnly(2031, 1, 1), change, end), BenefitRules.PremiumDue(change, null, end) }.Count(x => x));
    }

    [Theory]
    [InlineData("approve", 1000, 1000.0, null)]
    [InlineData("approve", 1000, 400.5, null)]
    [InlineData("approve", 1000, 1000.0001, BenefitRules.OverClaimed)]
    [InlineData("approve", 1000, null, BenefitRules.AmountInvalid)]
    [InlineData("approve", 1000, -1.0, BenefitRules.AmountInvalid)]
    [InlineData("approve", 1000, 0.0, BenefitRules.AmountInvalid)] // G8: an approval of nothing is a refusal, and says why
    [InlineData("reject", 1000, null, null)]
    [InlineData("maybe", 1000, 1.0, BenefitRules.AmountInvalid)]
    public void FR_HRM_CMP_05_an_approval_gives_an_amount_not_above_the_claim_and_a_rejection_none(string decision, double claimed, double? approved, string? expected) =>
        Assert.Equal(expected, BenefitRules.CheckDecision(decision, (decimal)claimed, approved is { } a ? (decimal)a : null));

    [Fact]
    public void FR_HRM_CMP_05_money_is_four_places_half_away_from_zero_and_null_stays_null()
    {
        Assert.Equal(1.2346m, BenefitRules.Money(1.23455m));
        Assert.Equal(-1.2346m, BenefitRules.Money(-1.23455m));
        Assert.Null(BenefitRules.Money(null));
    }

    [Fact]
    public void FR_HRM_CMP_05_the_benefit_permissions_are_declared_and_described_in_both_languages()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Compensation/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "comp.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "comp.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        foreach (var code in CompensationPermissions.HandWritten)
        {
            Assert.True(en.ContainsKey("permissions." + code), code);
        }

        foreach (var key in en.Keys.Where(k => k.StartsWith("errors.hrm.benefit.", StringComparison.Ordinal)))
        {
            Assert.False(string.IsNullOrWhiteSpace(ur[key]), key);
        }
    }
}
