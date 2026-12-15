using System.Text.Json;
using Erp.Hrm.Application.Positions;

namespace Erp.UnitTests.People;

/// <summary>Slice S1.73a instalment 2 (FR-HRM-POS-07, R-960): the pure rules of the job catalogue, competencies as the customer's own free codes.</summary>
public sealed class JobUnitTests
{
    [Fact]
    public void FR_HRM_POS_07_competencies_are_free_codes_trimmed_and_checked()
    {
        var (clean, error) = JobRules.CheckCompetencies([new JobCompetency(" negotiation ", " expert "), new JobCompetency("sql.basic", null), new JobCompetency("c-3_x", "")]);
        Assert.Null(error);
        Assert.Equal([("negotiation", "expert"), ("sql.basic", null), ("c-3_x", null)], clean!.Select(c => (c.Code, c.Level)));

        Assert.Null(JobRules.CheckCompetencies(null).Error);
        Assert.Empty(JobRules.CheckCompetencies(null).Clean!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("-leading")]
    [InlineData("a/b")]
    [InlineData("this-code-is-way-too-long-because-it-has-more-than-forty-characters")]
    public void FR_HRM_POS_07_a_competency_code_must_be_a_short_plain_code(string? code) =>
        Assert.Equal(JobRules.BadCompetencyCode, JobRules.CheckCompetencies([new JobCompetency(code, null)]).Error);

    [Fact]
    public void FR_HRM_POS_07_a_code_twice_in_any_case_or_too_many_entries_is_refused()
    {
        Assert.Equal(JobRules.DuplicateCompetency, JobRules.CheckCompetencies([new JobCompetency("Teamwork", null), new JobCompetency("teamwork", "high")]).Error);
        Assert.Equal(JobRules.TooManyCompetencies, JobRules.CheckCompetencies([.. Enumerable.Range(0, JobRules.MaxCompetencies + 1).Select(i => new JobCompetency("c" + i, null))]).Error);
        Assert.Equal(JobRules.TooLong, JobRules.CheckCompetencies([new JobCompetency("a", new string('x', JobRules.LevelLength + 1))]).Error);
    }

    [Fact]
    public void FR_HRM_POS_07_competencies_round_trip_through_the_stored_json_and_compare_in_order()
    {
        var list = new List<JobCompetency> { new("a", "high"), new("b", null) };
        using var json = JobRules.ToJson(list);
        Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
        Assert.Equal(list, JobRules.FromJson(json));
        Assert.True(JobRules.SameCompetencies(list, [new JobCompetency("A", "high"), new JobCompetency("b", null)]));
        Assert.False(JobRules.SameCompetencies(list, [new JobCompetency("b", null), new JobCompetency("a", "high")]));
        Assert.False(JobRules.SameCompetencies(list, [new JobCompetency("a", "low"), new JobCompetency("b", null)]));
        Assert.Empty(JobRules.FromJson(null));
    }
}
