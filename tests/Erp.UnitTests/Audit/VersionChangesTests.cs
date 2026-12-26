using System.Text.Json.Nodes;
using Erp.Kernel.Contracts.Audit;

namespace Erp.UnitTests.Audit;

/// <summary>What publishing a draft changes (S1.74d2; FR-ADM-NAV-04, FR-ADM-NAV-07, R-2082).</summary>
public sealed class VersionChangesTests
{
    private static string[] Lines(VersionChangeSummary s) => [.. s.Changes.Select(c => $"{c.Path}: {c.Before ?? "-"} > {c.After ?? "-"}")];

    [Fact]
    public void FR_ADM_NAV_07_steps_are_matched_by_their_key_and_only_what_differs_is_listed()
    {
        var before = JsonNode.Parse("""{"steps":[{"key":"manager","days":2,"approver":{"kind":"manager"}},{"key":"hr","days":3}],"bulk":true}""");
        var after = JsonNode.Parse("""{"steps":[{"key":"hr","days":3},{"key":"manager","days":4,"approver":{"kind":"role","role":"head"}},{"key":"ceo","days":1}],"bulk":true}""");
        var summary = VersionChanges.Of(3, before, after);
        Assert.Equal(3, summary.Against);
        Assert.Equal(["steps[manager].days: 2 > 4", "steps[manager].approver.kind: manager > role", "steps[manager].approver.role: - > head", "steps[ceo].key: - > ceo", "steps[ceo].days: - > 1", "steps: manager, hr > hr, manager, ceo"], Lines(summary));
        Assert.Empty(VersionChanges.Of(3, before, before!.DeepClone()).Changes);
    }

    [Fact]
    public void FR_ADM_NAV_07_a_first_version_is_all_new_a_removed_value_is_gone_and_plain_lists_are_one_value()
    {
        Assert.Equal(["months: - > 3"], Lines(VersionChanges.Of(null, null, JsonNode.Parse("""{"months":3}"""))));
        Assert.Equal(["months: 3 > -", "days: [1,2] > [1,3]"], Lines(VersionChanges.Of(1, JsonNode.Parse("""{"months":3,"days":[1,2]}"""), JsonNode.Parse("""{"days":[1,3]}"""))));
    }

    [Theory] // review S1.74d2 M1: in a leave policy an empty part means "yes, without a limit" and a missing one means "no"
    [InlineData("{\"days\":20}", "{\"days\":20,\"carryForward\":{},\"encashment\":{}}", "carryForward: - > {}|encashment: - > {}")]
    [InlineData("{\"days\":20,\"encashment\":{}}", "{\"days\":20}", "encashment: {} > -")]
    [InlineData("{\"encashment\":{\"max\":5}}", "{\"encashment\":{}}", "encashment.max: 5 > -|encashment: {…} > {}")]
    [InlineData("{\"encashment\":{\"max\":5}}", "{}", "encashment.max: 5 > -")]
    [InlineData("{\"encashment\":{}}", "{\"encashment\":{\"max\":5}}", "encashment.max: - > 5|encashment: {} > {…}")]
    [InlineData("{\"elections\":{\"a\":1}}", "{\"elections\":{\"a\":1,\"arrearsOfEarlierYears\":{}}}", "elections.arrearsOfEarlierYears: - > {}")]
    [InlineData("{\"tiers\":[{\"from\":1}]}", "{\"tiers\":[{\"from\":1},{}]}", "tiers[2]: - > {}")]
    [InlineData("{\"tiers\":[{\"from\":1}]}", "{\"tiers\":[]}", "tiers[1].from: 1 > -|tiers: […] > []")]
    [InlineData("{}", "{\"tiers\":[]}", "tiers: - > []")]
    public void FR_ADM_NAV_07_a_part_without_values_that_comes_goes_or_is_emptied_is_a_change(string before, string after, string expected) =>
        Assert.Equal(expected.Split('|'), Lines(VersionChanges.Of(1, JsonNode.Parse(before), JsonNode.Parse(after))));

    [Fact]
    public void FR_ADM_NAV_07_a_text_lists_the_lines_that_went_and_came_and_says_when_there_are_more()
    {
        Assert.Equal(["line 2: b > -", "line 2: - > B", "line 5: - > e"], Lines(VersionChanges.OfText(1, "a\nb\nc\nd", "a\r\nB\r\nc\r\nd\r\ne")));
        Assert.Empty(VersionChanges.OfText(1, "a\nb", "a\r\nb").Changes);
        var many = VersionChanges.OfText(1, string.Join('\n', Enumerable.Range(0, 3000).Select(i => "x" + i)), string.Join('\n', Enumerable.Range(0, 3000).Select(i => "y" + i)));
        Assert.Equal((VersionChanges.Most, true), (many.Changes.Count, many.More));
    }
}
