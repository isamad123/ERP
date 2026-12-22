using Erp.Kernel.Application.Org;

namespace Erp.UnitTests.Org;

/// <summary>The periods of a fiscal year (slice S1.74c, FR-KRN-ORG-05, R-1705).</summary>
public sealed class FiscalRulesTests
{
    [Fact]
    public void FR_KRN_ORG_05_S174c_a_july_year_has_twelve_months_and_its_adjustment_periods_on_the_last_day()
    {
        var plan = FiscalRules.Generate("monthly", 7, 2, new DateOnly(2026, 7, 1), false)!;

        Assert.Equal(14, plan.Count);
        Assert.Equal((new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)), (plan[0].StartsOn, plan[0].EndsOn));
        Assert.Equal(new DateOnly(2027, 6, 30), plan[11].EndsOn);
        Assert.All(plan.Skip(12), p => Assert.Equal((true, new DateOnly(2027, 6, 30), new DateOnly(2027, 6, 30)), (p.IsAdjustment, p.StartsOn, p.EndsOn)));
        Assert.Equal([13, 14], plan.Skip(12).Select(p => p.Number));
    }

    [Theory]
    [InlineData("four_four_five", 12, new[] { 4, 4, 5 })]
    [InlineData("four_five_four", 12, new[] { 4, 5, 4 })]
    [InlineData("five_four_four", 12, new[] { 5, 4, 4 })]
    [InlineData("thirteen_periods", 13, new[] { 4, 4, 4 })]
    public void FR_KRN_ORG_05_S174c_week_based_years_are_52_weeks_without_gaps_and_a_53rd_week_goes_to_the_last(string pattern, int count, int[] firstQuarter)
    {
        var plan = FiscalRules.Generate(pattern, 7, 0, new DateOnly(2026, 6, 28), false)!;

        Assert.Equal(count, plan.Count);
        Assert.Equal(firstQuarter.Select(w => w * 7), plan.Take(3).Select(p => p.EndsOn.DayNumber - p.StartsOn.DayNumber + 1));
        Assert.Equal(52 * 7, plan[^1].EndsOn.DayNumber - plan[0].StartsOn.DayNumber + 1);
        Assert.All(plan.Zip(plan.Skip(1)), pair => Assert.Equal(pair.First.EndsOn.AddDays(1), pair.Second.StartsOn));

        var long53 = FiscalRules.Generate(pattern, 7, 0, new DateOnly(2026, 6, 28), true)!;
        Assert.Equal(53 * 7, long53[^1].EndsOn.DayNumber - long53[0].StartsOn.DayNumber + 1);
        Assert.Equal(plan.Take(count - 1), long53.Take(count - 1));
    }

    [Fact]
    public void FR_KRN_ORG_05_S174c_wrong_start_dates_are_refused_and_statuses_only_move_forward_or_reopen_a_soft_close()
    {
        Assert.Null(FiscalRules.Generate("monthly", 7, 0, new DateOnly(2026, 7, 2), false));
        Assert.Null(FiscalRules.Generate("monthly", 7, 0, new DateOnly(2026, 8, 1), false));
        Assert.Null(FiscalRules.Generate("monthly", 7, 0, new DateOnly(2026, 7, 1), true));
        Assert.Null(FiscalRules.Generate("four_four_five", 7, 0, new DateOnly(2026, 8, 1), false));
        Assert.NotNull(FiscalRules.Generate("four_four_five", 1, 0, new DateOnly(2025, 12, 28), false));

        var statuses = new[] { "future", "open", "soft_closed", "closed" };
        var allowed = statuses.SelectMany(_ => statuses, (from, to) => (from, to)).Where(p => FiscalRules.MayMove(p.from, p.to)).ToList();
        Assert.Equal([("future", "open"), ("open", "soft_closed"), ("soft_closed", "open"), ("soft_closed", "closed")], allowed);
    }
}
