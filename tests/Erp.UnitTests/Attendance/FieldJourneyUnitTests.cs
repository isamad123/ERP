#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;

namespace Erp.UnitTests.Attendance;

/// <summary>The pure rules of field journey assignments (slice S1.81a, CR-199 Part A; R-1915 to R-1918).</summary>
[Trait("Requirement", "CR-199")]
public sealed class FieldJourneyUnitTests
{
    private static readonly DateOnly Today = new(2026, 12, 24);
    private static readonly Dictionary<Guid, IReadOnlySet<Guid>> NoTrees = [];

    private static PolicyAttributes Who(Guid id, Guid? unit = null, bool details = true) =>
        new(id, Guid.NewGuid(), "permanent", "active", details, unit, null, null, null, JsonDocument.Parse("{}").RootElement, null);

    private static FieldJourneyVersion Named(Guid maker, Guid? approver, params Guid[] members) => new(Guid.NewGuid(), null, members.ToHashSet(), Today, null, false, maker, approver);

    [Fact]
    public void CR_199_R_1916_a_first_day_is_tomorrow_at_the_earliest_and_the_end_comes_after_it()
    {
        Assert.Equal([FieldJourneyRules.TooEarly], FieldJourneyRules.Dates(null, null, Today)["validFrom"]);
        Assert.Equal([FieldJourneyRules.TooEarly], FieldJourneyRules.Dates(Today.AddDays(-1), null, Today)["validFrom"]);
        Assert.Equal([FieldJourneyRules.TooEarly], FieldJourneyRules.Dates(Today, null, Today)["validFrom"]);
        Assert.Empty(FieldJourneyRules.Dates(Today.AddDays(1), null, Today));
        Assert.Equal([FieldJourneyRules.ToBeforeFrom], FieldJourneyRules.Dates(Today.AddDays(1), Today.AddDays(1), Today)["validTo"]);
        Assert.Empty(FieldJourneyRules.Dates(Today.AddDays(1), Today.AddDays(2), Today));
    }

    [Theory]
    [InlineData(1, 0, true)] // not set: every assignment waits
    [InlineData(5, 5, false)]
    [InlineData(6, 5, true)]
    [InlineData(1, 5, false)]
    public void CR_199_R_1918_more_people_than_the_company_s_number_need_a_second_person_and_without_a_number_everybody_does(int people, int above, bool needed) =>
        Assert.Equal(needed, FieldJourneyRules.NeedsSecondPerson(people, above));

    [Fact]
    public void CR_199_R_1918_an_approval_after_the_first_day_starts_the_next_day_never_earlier()
    {
        Assert.Equal(Today.AddDays(3), FieldJourneyRules.StartAfterApproval(Today.AddDays(3), Today));
        Assert.Equal(Today.AddDays(1), FieldJourneyRules.StartAfterApproval(Today, Today));
        Assert.Equal(Today.AddDays(1), FieldJourneyRules.StartAfterApproval(Today.AddDays(-9), Today));
    }

    [Fact]
    public void CR_199_R_1916_a_change_ends_what_runs_withdraws_what_has_not_started_and_leaves_what_is_over()
    {
        var day = Today.AddDays(5);
        Assert.Equal(FieldJourneyEffect.End, FieldJourneyRules.EffectOn(Today, null, false, day));
        Assert.Equal(FieldJourneyEffect.End, FieldJourneyRules.EffectOn(Today, day.AddDays(1), false, day));
        Assert.Equal(FieldJourneyEffect.None, FieldJourneyRules.EffectOn(Today, day, false, day));
        Assert.Equal(FieldJourneyEffect.Withdraw, FieldJourneyRules.EffectOn(day, null, false, day));
        Assert.Equal(FieldJourneyEffect.Withdraw, FieldJourneyRules.EffectOn(day.AddDays(4), null, false, day));
        Assert.Equal(FieldJourneyEffect.None, FieldJourneyRules.EffectOn(day.AddDays(4), null, true, day));
    }

    [Fact]
    public void CR_199_a_version_is_in_force_from_its_first_day_to_the_day_before_its_end_and_never_when_withdrawn()
    {
        var v = Named(Guid.NewGuid(), null, Guid.NewGuid()) with { From = Today, To = Today.AddDays(2) };
        Assert.False(FieldJourneyRules.InForce(v, Today.AddDays(-1)));
        Assert.True(FieldJourneyRules.InForce(v, Today));
        Assert.True(FieldJourneyRules.InForce(v, Today.AddDays(1)));
        Assert.False(FieldJourneyRules.InForce(v, Today.AddDays(2)));
        Assert.False(FieldJourneyRules.InForce(v with { Withdrawn = true }, Today));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public void CR_199_R_1917_nobody_is_covered_by_an_assignment_they_made_or_approved_whatever_it_says()
    {
        var (maker, approver, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var employment = Guid.NewGuid();
        var v = Named(maker, approver, employment);
        Assert.False(FieldJourneyRules.Covers(v, Who(employment), maker, NoTrees));
        Assert.False(FieldJourneyRules.Covers(v, Who(employment), approver, NoTrees));
        Assert.True(FieldJourneyRules.Covers(v, Who(employment), other, NoTrees));
        Assert.True(FieldJourneyRules.Covers(v, Who(employment), null, NoTrees)); // an employee without a user
        Assert.True(FieldJourneyRules.Names(v, Who(employment), NoTrees)); // it does name them: that is why making it is refused
        Assert.False(FieldJourneyRules.Covers(v, Who(Guid.NewGuid()), other, NoTrees));
    }

    [Fact]
    public void CR_199_R_1915_a_unit_covers_its_own_people_and_its_sub_units_only_when_it_says_so()
    {
        var (unit, below) = (Guid.NewGuid(), Guid.NewGuid());
        var trees = new Dictionary<Guid, IReadOnlySet<Guid>> { [unit] = new HashSet<Guid> { unit, below } };
        var alone = Named(Guid.NewGuid(), null) with { Rule = FieldJourneyRules.UnitRule(unit, false) };
        var deep = alone with { Rule = FieldJourneyRules.UnitRule(unit, true) };
        Assert.True(FieldJourneyRules.Covers(alone, Who(Guid.NewGuid(), unit), null, trees));
        Assert.False(FieldJourneyRules.Covers(alone, Who(Guid.NewGuid(), below), null, trees));
        Assert.True(FieldJourneyRules.Covers(deep, Who(Guid.NewGuid(), below), null, trees));
        Assert.False(FieldJourneyRules.Covers(deep, Who(Guid.NewGuid(), below, details: false), null, trees)); // no job details that day: no rule matches
        Assert.Equal([unit], PolicyRules.SubtreeRoots(deep.Rule!));
    }
}
