using System.Text.Json;
using Erp.Hrm.Application.Compensation;

namespace Erp.UnitTests.Compensation;

/// <summary>Pure increment rules (slice S1.44a Build item 2, FR-HRM-CMP-02): hand-computed values in decimal, the budget position, guidelines and the cycle's moves.</summary>
public sealed class IncrementUnitTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void FR_HRM_CMP_02_a_percentage_gives_the_amount_and_an_amount_gives_the_percentage()
    {
        Assert.Equal(110000m, IncrementRules.AmountFromPercent(100000m, 10m));
        Assert.Equal(103333.33m, IncrementRules.AmountFromPercent(100000m, 3.33333m));
        Assert.Equal(10m, IncrementRules.PercentFromAmount(100000m, 110000m));
        Assert.Equal(3.3333m, IncrementRules.PercentFromAmount(90000m, 93000m));
        Assert.Null(IncrementRules.PercentFromAmount(0m, 10m)); // never a guess
    }

    [Fact]
    public void FR_HRM_CMP_02_a_recommendation_is_an_amount_or_a_percentage_never_both_never_a_cut()
    {
        Assert.Equal((105000m, 5m, (string?)null), IncrementRules.Resolve(100000m, null, 5m));
        Assert.Equal((105000m, 5m, (string?)null), IncrementRules.Resolve(100000m, 105000m, null));
        Assert.Equal(IncrementRules.PercentAndAmount, IncrementRules.Resolve(100000m, 105000m, 5m).Error);
        Assert.Equal(IncrementRules.Required, IncrementRules.Resolve(100000m, null, null).Error);
        Assert.Equal(IncrementRules.BelowCurrent, IncrementRules.Resolve(100000m, 99000m, null).Error);
        Assert.Equal(IncrementRules.BelowCurrent, IncrementRules.Resolve(100000m, null, -1m).Error);
        Assert.Equal(IncrementRules.NegativeAmount, IncrementRules.Resolve(100000m, -5m, null).Error);
        Assert.Equal(0m, IncrementRules.Resolve(100000m, 100000m, null).Percent); // no raise is allowed (the manager can leave it)
    }

    [Fact]
    public void FR_HRM_CMP_02_budget_100_with_raises_of_110_shows_the_overrun_and_blocks_approval_beyond_it()
    {
        var position = IncrementRules.Position(100m, [(IncrementRules.Approved, 60m), (IncrementRules.HrReviewed, 30m), (IncrementRules.Recommended, 20m), (IncrementRules.Rejected, 500m), (IncrementRules.Proposed, 40m)]);
        Assert.Equal(60m, position.Committed);
        Assert.Equal(30m, position.InApproval);
        Assert.Equal(20m, position.Recommended);
        Assert.Equal(-10m, position.Left);
        Assert.True(position.Over);
        Assert.True(IncrementRules.ExceedsBudget(100m, 60m, 50m)); // 110 beyond 100
        Assert.False(IncrementRules.ExceedsBudget(100m, 60m, 40m)); // exactly the budget is inside it
        Assert.False(IncrementRules.ExceedsBudget(null, 1_000_000m, 1_000_000m)); // no budget set: nothing to exceed
        Assert.Null(IncrementRules.Position(null, [(IncrementRules.Approved, 10m)]).Left);
    }

    [Fact]
    public void FR_HRM_CMP_02_guidelines_are_the_customers_percent_per_rating_and_only_a_suggestion()
    {
        var guidelines = Json("""{"ratings":[{"rating":"A","percent":8},{"rating":"B","percent":5.5}]}""");
        Assert.Null(IncrementRules.CheckGuidelines(guidelines));
        Assert.Equal(8m, IncrementRules.SuggestedPercent(guidelines, "A"));
        Assert.Equal(5.5m, IncrementRules.SuggestedPercent(guidelines, "B"));
        Assert.Null(IncrementRules.SuggestedPercent(guidelines, "C"));
        Assert.Null(IncrementRules.SuggestedPercent(guidelines, null));
        Assert.Null(IncrementRules.CheckGuidelines(Json("{}")));
        Assert.Equal(IncrementRules.GuidelinesInvalid, IncrementRules.CheckGuidelines(Json("""{"ratings":[{"rating":"A","percent":-1}]}""")));
        Assert.Equal(IncrementRules.GuidelinesInvalid, IncrementRules.CheckGuidelines(Json("""{"ratings":[{"rating":"A","percent":1},{"rating":"A","percent":2}]}""")));
        Assert.Equal(IncrementRules.GuidelinesInvalid, IncrementRules.CheckGuidelines(Json("""{"other":1}""")));
        Assert.Equal(IncrementRules.GuidelinesInvalid, IncrementRules.CheckGuidelines(Json("[]")));
    }

    [Theory]
    [InlineData("draft", "open", "open")]
    [InlineData("open", "review", "in_review")]
    [InlineData("in_review", "finalize", "approved")]
    [InlineData("in_review", "reopen", "open")]
    [InlineData("approved", "close", "closed")]
    [InlineData("draft", "finalize", null)]
    [InlineData("open", "finalize", null)]
    [InlineData("closed", "open", null)]
    [InlineData("closed", "close", null)]
    public void FR_HRM_CMP_02_a_cycle_moves_only_along_its_states(string from, string action, string? to) =>
        Assert.Equal(to, IncrementRules.Move(from, action));
}
