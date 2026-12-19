using System.Text.Json;
using Erp.Hrm.Application.Positions;

namespace Erp.UnitTests.People;

/// <summary>Slice S1.73a instalment 2 (FR-HRM-POS-05, R-959): the pure rules of the restructure tool, plans and impact.</summary>
public sealed class RestructureRulesTests
{
    private static readonly Guid Unit = Guid.CreateVersion7();
    private static readonly Guid Other = Guid.CreateVersion7();
    private static readonly Guid P1 = Guid.CreateVersion7();
    private static readonly Guid P2 = Guid.CreateVersion7();
    private static readonly Guid P3 = Guid.CreateVersion7();

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static PositionFact Fact(string code, decimal budget, string? reportsTo = null, params (Guid Id, decimal Fte)[] holders) =>
        new(code, "Title " + code, Unit, reportsTo, budget, [.. holders.Select(h => new HolderFact(h.Id, h.Fte))]);

    private static PlanStep Step(string kind, string plan)
    {
        var (step, error) = RestructureRules.Parse(kind, Json(plan));
        Assert.Null(error);
        return step!;
    }

    [Fact]
    public void FR_HRM_POS_05_a_plan_is_read_by_its_kind_and_a_bad_plan_is_refused_with_a_key()
    {
        Assert.Equal(new MoveStep("A", Other, "B", false, true), Step("move", $"{{\"position\":\"A\",\"orgUnitId\":\"{Other}\",\"reportsToPosition\":\"B\",\"moveHolders\":true}}"));
        Assert.Equal(new MergeStep("A", "B", true), Step("merge", "{\"from\":\"A\",\"into\":\"B\",\"addBudget\":true}"));
        var split = (SplitStep)Step("split", $"{{\"from\":\"A\",\"remainingFte\":1,\"parts\":[{{\"code\":\"A2\",\"budgetedFte\":\"2.5\",\"holders\":[\"{P1}\"]}}]}}");
        Assert.Equal(1m, split.RemainingFte);
        Assert.Equal(2.5m, split.Parts[0].BudgetedFte);
        Assert.Equal([P1], split.Parts[0].Holders);
        Assert.Equal(new ReassignStep("B", [P1, P2], null), Step("reassign", $"{{\"to\":\"B\",\"employmentIds\":[\"{P1}\",\"{P2}\"]}}"), new ReassignComparer());

        Assert.Equal(RestructureRules.BadKind, RestructureRules.Parse("salary", Json("{}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("move", Json("[]")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("move", Json("{\"position\":5}")).Error);
        Assert.Equal(RestructureRules.NothingToDo, RestructureRules.Parse("move", Json("{\"position\":\"A\"}")).Error);
        Assert.Equal(RestructureRules.SameCode, RestructureRules.Parse("move", Json("{\"position\":\"A\",\"reportsToPosition\":\"a\"}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("move", Json("{\"position\":\"A\",\"reportsToPosition\":\"B\",\"clearReportsTo\":true}")).Error);
        Assert.Equal(RestructureRules.SameCode, RestructureRules.Parse("merge", Json("{\"from\":\"A\",\"into\":\"a\"}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("merge", Json("{\"from\":\"A\"}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("split", Json("{\"from\":\"A\",\"parts\":[]}")).Error);
        Assert.Equal(RestructureRules.NegativeBudget, RestructureRules.Parse("split", Json("{\"from\":\"A\",\"remainingFte\":-1,\"parts\":[{\"code\":\"X\",\"budgetedFte\":1}]}")).Error);
        Assert.Equal(RestructureRules.SameCode, RestructureRules.Parse("split", Json("{\"from\":\"A\",\"parts\":[{\"code\":\"X\",\"budgetedFte\":1},{\"code\":\"x\",\"budgetedFte\":1}]}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("reassign", Json("{\"to\":\"B\",\"employmentIds\":[\"not-a-guid\"]}")).Error);
        Assert.Equal(RestructureRules.BadPlan, RestructureRules.Parse("reassign", Json("{\"to\":\"B\",\"employmentIds\":[]}")).Error);
    }

    private sealed class ReassignComparer : IEqualityComparer<PlanStep>
    {
        public bool Equals(PlanStep? x, PlanStep? y) => x is ReassignStep a && y is ReassignStep b && a.To == b.To && a.EmploymentIds.SequenceEqual(b.EmploymentIds) && a.OrgUnitId == b.OrgUnitId;

        public int GetHashCode(PlanStep obj) => 0;
    }

    [Fact]
    public void FR_HRM_POS_05_a_merge_moves_the_people_closes_the_source_and_shows_strength_before_and_after()
    {
        var facts = new[] { Fact("A", 2m, null, (P1, 1m), (P2, 1m)), Fact("B", 3m, null, (P3, 1m)) };
        var impact = RestructureRules.Impact([Step("merge", "{\"from\":\"A\",\"into\":\"B\",\"addBudget\":true}")], facts, new HashSet<string>());
        var a = impact.Positions.Single(l => l.Code == "A");
        var b = impact.Positions.Single(l => l.Code == "B");
        Assert.True(a.Closed);
        Assert.Equal((2m, 2m, 2m, 0m), (a.BudgetBefore, a.FilledBefore, a.BudgetAfter, a.FilledAfter));
        Assert.Equal((3m, 1m, 5m, 3m), (b.BudgetBefore, b.FilledBefore, b.BudgetAfter, b.FilledAfter));
        Assert.True(impact.CanPublish);

        // Without the budget the merge leaves B over its budget of 3 (three people from a budget of 3 is fine; four is not).
        var tight = RestructureRules.Impact([Step("merge", "{\"from\":\"A\",\"into\":\"B\"}")], [Fact("A", 2m, null, (P1, 1m), (P2, 1m)), Fact("B", 3m, null, (P3, 1m), (Guid.CreateVersion7(), 1m))], new HashSet<string>());
        Assert.Equal(["B"], tight.OverBudget);
        Assert.False(tight.CanPublish);
    }

    [Fact]
    public void FR_HRM_POS_05_reporting_lines_that_would_break_and_people_whose_position_ends_are_listed()
    {
        var facts = new[] { Fact("A", 1m, null, (P1, 1m)), Fact("B", 1m), Fact("C", 1m, "A"), Fact("D", 1m, "A") };

        // C and D report to A; A is merged away, C is pointed elsewhere by a move, D is left with a broken line.
        var impact = RestructureRules.Impact([Step("merge", "{\"from\":\"A\",\"into\":\"B\"}"), Step("move", "{\"position\":\"C\",\"reportsToPosition\":\"B\"}")], facts, new HashSet<string>());
        Assert.Equal([("D", "A")], impact.BrokenLines);

        // Closing a position (a split with nothing remaining) while a person is not moved leaves them without a position.
        var ended = RestructureRules.Impact([Step("split", $"{{\"from\":\"A\",\"remainingFte\":0,\"parts\":[{{\"code\":\"A2\",\"budgetedFte\":1,\"holders\":[]}}]}}")], [Fact("A", 1m, null, (P1, 1m))], new HashSet<string>());
        Assert.Equal("A", Assert.Single(ended.EndedWithPeople).Position);
        Assert.Equal([P1], ended.EndedWithPeople[0].People);
        Assert.False(ended.CanPublish);
    }

    [Fact]
    public void FR_HRM_POS_05_a_split_makes_new_positions_with_the_named_people_and_the_source_keeps_the_rest()
    {
        var facts = new[] { Fact("A", 4m, null, (P1, 1m), (P2, 1m), (P3, 1m)) };
        var plan = $"{{\"from\":\"A\",\"remainingFte\":2,\"parts\":[{{\"code\":\"A-N\",\"title\":\"North\",\"budgetedFte\":2,\"holders\":[\"{P2}\",\"{P3}\"]}}]}}";
        var impact = RestructureRules.Impact([Step("split", plan)], facts, new HashSet<string>());
        var source = impact.Positions.Single(l => l.Code == "A");
        var part = impact.Positions.Single(l => l.Code == "A-N");
        Assert.Equal((4m, 3m, 2m, 1m, false), (source.BudgetBefore, source.FilledBefore, source.BudgetAfter, source.FilledAfter, source.Closed));
        Assert.True(part.IsNew);
        Assert.Equal((0m, 0m, 2m, 2m, "North"), (part.BudgetBefore, part.FilledBefore, part.BudgetAfter, part.FilledAfter, part.Title));
        Assert.True(impact.CanPublish);

        // A code already used, and a person who is not in the source, are problems with the step number.
        var bad = RestructureRules.Impact([Step("split", $"{{\"from\":\"A\",\"remainingFte\":2,\"parts\":[{{\"code\":\"used\",\"budgetedFte\":1,\"holders\":[\"{Guid.CreateVersion7()}\"]}}]}}")], facts, new HashSet<string> { "used" });
        Assert.Contains(bad.Problems, p => p.Step == 1 && p.Error == RestructureRules.CodeTaken);
        Assert.False(bad.CanPublish);
    }

    [Fact]
    public void FR_HRM_POS_05_a_reassignment_moves_people_between_positions_and_unknown_positions_and_repeats_are_problems()
    {
        var facts = new[] { Fact("A", 2m, null, (P1, 1m)), Fact("B", 2m) };
        var impact = RestructureRules.Impact([Step("reassign", $"{{\"to\":\"B\",\"employmentIds\":[\"{P1}\"]}}")], facts, new HashSet<string>());
        Assert.Equal(1m, impact.Positions.Single(l => l.Code == "B").FilledAfter);
        Assert.Equal(0m, impact.Positions.Single(l => l.Code == "A").FilledAfter);

        var again = RestructureRules.Impact([Step("reassign", $"{{\"to\":\"B\",\"employmentIds\":[\"{P1}\"]}}"), Step("reassign", $"{{\"to\":\"A\",\"employmentIds\":[\"{P1}\"]}}")], facts, new HashSet<string>());
        Assert.Contains(again.Problems, p => p.Step == 2 && p.Error == RestructureRules.PersonTwice);

        var unknown = RestructureRules.Impact([Step("reassign", $"{{\"to\":\"Z\",\"employmentIds\":[\"{P1}\"]}}"), Step("merge", "{\"from\":\"B\",\"into\":\"Q\"}")], facts, new HashSet<string>());
        Assert.Equal([(1, RestructureRules.UnknownPosition, "Z"), (2, RestructureRules.UnknownPosition, "Q")], unknown.Problems);
        Assert.False(unknown.CanPublish);
    }

    [Fact]
    public void FR_HRM_POS_05_a_closed_position_cannot_be_used_again_and_codes_are_matched_in_any_case()
    {
        var facts = new[] { Fact("A", 1m, null, (P1, 1m)), Fact("B", 1m), Fact("C", 1m) };
        var impact = RestructureRules.Impact([Step("merge", "{\"from\":\"a\",\"into\":\"B\"}"), Step("move", "{\"position\":\"A\",\"orgUnitId\":\"" + Other + "\"}")], facts, new HashSet<string>());
        Assert.Contains(impact.Problems, p => p.Step == 2 && p.Error == RestructureRules.PositionTwice);
        Assert.Equal(1m, impact.Positions.Single(l => l.Code == "B").FilledAfter);
        Assert.Equal(["merge", "move", "reassign", "split"], RestructureKinds.All.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void S173a_M4_FR_HRM_POS_05_publication_moves_exactly_the_people_the_approval_fixed()
    {
        var (a, b, c) = (Guid.Parse("00000000-0000-0000-0000-00000000000a"), Guid.Parse("00000000-0000-0000-0000-00000000000b"), Guid.Parse("00000000-0000-0000-0000-00000000000c"));

        var same = RestructureRules.Differences([a, b], [b, a]);
        Assert.Empty(same.Added);
        Assert.Empty(same.Removed);

        // Placed in a merged position after the approval: added; taken out since: removed. Either refuses the publication.
        var changed = RestructureRules.Differences([a, b], [a, c]);
        Assert.Equal([c], changed.Added);
        Assert.Equal([b], changed.Removed);

        // An approval that fixed nobody (made before the review) moves nobody: everyone found now is added.
        Assert.Equal([a], RestructureRules.Differences(null, [a]).Added);
        Assert.Empty(RestructureRules.Differences(null, []).Added);
    }
}
