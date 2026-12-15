using Erp.Hrm.Application.Employments;

namespace Erp.UnitTests.People;

/// <summary>Slice S1.73a instalment 2 (FR-HRM-EMP-13, R-956): the pure rules of concurrent employments.</summary>
public sealed class ConcurrencyRulesTests
{
    private static readonly Guid A = Guid.CreateVersion7();
    private static readonly Guid B = Guid.CreateVersion7();

    private static CurrentEmployment Cur(Guid company, string type, bool primary = false) => new(Guid.CreateVersion7(), company, type, primary);

    [Fact]
    public void FR_HRM_EMP_13_a_second_employment_needs_a_current_one_to_be_concurrent_with()
    {
        Assert.Equal(ConcurrencyRules.NoCurrent, ConcurrencyRules.CheckNew(A, "permanent", []));
        Assert.Null(ConcurrencyRules.CheckNew(A, "consultant", [Cur(A, "permanent", true)]));
    }

    [Theory]
    [InlineData("permanent", "permanent", true)]
    [InlineData("Permanent", "permanent", true)] // any case
    [InlineData("consultant", "permanent", false)]
    public void FR_HRM_EMP_13_the_same_company_needs_another_employee_type(string held, string wanted, bool refused) =>
        Assert.Equal(refused ? ConcurrencyRules.SameType : null, ConcurrencyRules.CheckNew(A, wanted, [Cur(A, held, true)]));

    [Fact]
    public void FR_HRM_EMP_13_another_company_may_use_the_same_type_and_one_clash_among_several_refuses()
    {
        Assert.Null(ConcurrencyRules.CheckNew(B, "permanent", [Cur(A, "permanent", true)]));
        Assert.Equal(ConcurrencyRules.SameType, ConcurrencyRules.CheckNew(B, "permanent", [Cur(A, "permanent", true), Cur(B, "permanent")]));
    }

    [Fact]
    public void FR_HRM_EMP_13_only_a_current_not_main_employment_of_the_person_becomes_main()
    {
        var main = Cur(A, "permanent", true);
        var other = Cur(B, "permanent");
        Assert.Null(ConcurrencyRules.CheckPrimaryChange(other, [main, other]));
        Assert.Equal(ConcurrencyRules.AlreadyPrimary, ConcurrencyRules.CheckPrimaryChange(main, [main, other]));
        Assert.Equal(ConcurrencyRules.NothingToChange, ConcurrencyRules.CheckPrimaryChange(main, [main]));
        Assert.Equal(ConcurrencyRules.NotSamePerson, ConcurrencyRules.CheckPrimaryChange(Cur(B, "consultant"), [main, other])); // not one of the person's current employments
        Assert.Null(ConcurrencyRules.CheckPrimaryChange(other, [other, Cur(A, "consultant")])); // no main at the moment: any current one may be chosen
    }

    [Fact]
    public void FR_HRM_EMP_13_when_the_main_one_ends_only_a_single_other_one_is_chosen_for_the_person()
    {
        var only = Cur(B, "permanent");
        Assert.Equal(only.Id, ConcurrencyRules.SoleSurvivor([only]));
        Assert.Null(ConcurrencyRules.SoleSurvivor([]));
        Assert.Null(ConcurrencyRules.SoleSurvivor([only, Cur(A, "consultant")])); // two or more: a person chooses, through the approved change
    }
}
