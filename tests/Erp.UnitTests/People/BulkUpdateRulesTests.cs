using Erp.Hrm.Application.Employments;

namespace Erp.UnitTests.People;

/// <summary>Slice S1.73a instalment 2 (FR-HRM-EMP-12, R-955): the pure rules of bulk updates.</summary>
public sealed class BulkUpdateRulesTests
{
    private static readonly Guid Unit = Guid.CreateVersion7();
    private static readonly Guid Branch = Guid.CreateVersion7();
    private static readonly DateOnly Day = new(2026, 3, 1);

    private static AssignmentValues Values(string title = "Officer", Guid? grade = null, string? schedule = null, decimal fte = 1m, Guid? payGroup = null) =>
        new(Unit, Branch, null, null, grade, title, null, schedule, fte, payGroup);

    [Fact]
    public void FR_HRM_EMP_12_only_assignment_and_job_fields_and_the_pay_group_can_change_never_an_amount_or_a_statutory_or_personal_field()
    {
        Assert.Equal(["org_unit_id", "branch_id", "location_id", "position_id", "grade_id", "title", "manager_employment_id", "work_schedule", "fte", "pay_group_id"], BulkUpdateRules.Fields.Select(f => f.Code));
        Assert.All(["salary", "basicSalary", "costAllocation", "isActing", "dateOfBirth", "iban", "cnic", "employeeType", "status", "joiningDate"], name => Assert.Null(BulkUpdateRules.FieldOf(name)));
        Assert.Equal("grade_id", BulkUpdateRules.FieldOf("gradeId")!.Code);
        Assert.Equal("grade_id", BulkUpdateRules.FieldOf("grade_id")!.Code);
        Assert.Null(BulkUpdateRules.FieldOf(null));
    }

    [Fact]
    public void FR_HRM_EMP_12_a_value_is_read_by_its_kind()
    {
        var id = Guid.CreateVersion7();
        Assert.Equal((id.ToString("D"), null), BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("orgUnitId")!, "  " + id.ToString("N").ToUpperInvariant() + " "));
        Assert.Equal(BulkUpdateRules.BadValue, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("orgUnitId")!, "not-a-guid").Error);
        Assert.Equal(BulkUpdateRules.BadValue, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("gradeId")!, Guid.Empty.ToString()).Error);
        Assert.Equal(BulkUpdateRules.ValueRequired, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("title")!, "  ").Error);
        Assert.Equal(("Senior officer", null), BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("title")!, " Senior officer "));
        Assert.Equal(BulkUpdateRules.BadValue, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("title")!, new string('x', 201)).Error);
        Assert.Equal(("0.5", null), BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("fte")!, "0.50"));
        Assert.Equal(BulkUpdateRules.BadValue, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("fte")!, "1.5").Error); // a full-time equivalent is above 0 and at most 1
        Assert.Equal(BulkUpdateRules.BadValue, BulkUpdateRules.Parse(BulkUpdateRules.FieldOf("fte")!, "0").Error);
    }

    [Fact]
    public void FR_HRM_EMP_12_a_person_is_planned_unchanged_or_blocked_with_the_reason()
    {
        Assert.Equal((BulkUpdateRules.Planned, (string?)null), BulkUpdateRules.Classify(true, Day.AddDays(-30), Day, true, "Officer", "Senior officer"));
        Assert.Equal((BulkUpdateRules.Unchanged, (string?)null), BulkUpdateRules.Classify(true, Day.AddDays(-30), Day, true, "Senior officer", "senior officer")); // any case
        Assert.Equal((BulkUpdateRules.Unchanged, (string?)null), BulkUpdateRules.Classify(true, Day.AddDays(-30), Day, true, null, null)); // empty is empty
        Assert.Equal((BulkUpdateRules.Blocked, BulkUpdateRules.ItemNotCurrent), BulkUpdateRules.Classify(false, Day.AddDays(-30), Day, true, "a", "b"));
        Assert.Equal((BulkUpdateRules.Blocked, BulkUpdateRules.ItemBeforeJoining), BulkUpdateRules.Classify(true, Day.AddDays(1), Day, true, "a", "b"));
        Assert.Equal((BulkUpdateRules.Blocked, BulkUpdateRules.ItemNoAssignment), BulkUpdateRules.Classify(true, Day.AddDays(-30), Day, false, null, "b"));
    }

    [Fact]
    public void FR_HRM_EMP_12_the_event_part_sets_or_clears_exactly_one_field()
    {
        var grade = Guid.CreateVersion7();
        Assert.Equal(grade, BulkUpdateRules.Assignment(BulkUpdateRules.FieldOf("gradeId")!, grade.ToString("D"), clear: false).GradeId);
        var cleared = BulkUpdateRules.Assignment(BulkUpdateRules.FieldOf("gradeId")!, null, clear: true);
        Assert.Equal(["gradeId"], cleared.Clear);
        Assert.Null(cleared.GradeId);
        var title = BulkUpdateRules.Assignment(BulkUpdateRules.FieldOf("title")!, "Analyst", clear: false);
        Assert.Equal("Analyst", title.Title);
        Assert.Null(title.PayGroupId);
        Assert.Null(title.CostAllocation);
        Assert.Equal(0.5m, BulkUpdateRules.Assignment(BulkUpdateRules.FieldOf("fte")!, "0.5", clear: false).Fte);
    }

    [Fact]
    public void FR_HRM_EMP_12_a_rollback_puts_back_the_old_value_or_clears_an_optional_field_and_refuses_a_required_one_with_nothing_to_go_back_to()
    {
        Assert.Equal("Officer", BulkUpdateRules.Restore(BulkUpdateRules.FieldOf("title")!, "Officer")!.Title);
        Assert.Equal(["gradeId"], BulkUpdateRules.Restore(BulkUpdateRules.FieldOf("gradeId")!, null)!.Clear); // had none: back to none
        Assert.Null(BulkUpdateRules.Restore(BulkUpdateRules.FieldOf("title")!, null)); // a required field has nothing to go back to
    }

    [Fact]
    public void FR_HRM_EMP_12_a_filter_matches_by_every_part_given_and_an_empty_filter_is_not_a_selection()
    {
        var grade = Guid.CreateVersion7();
        var a = Values(grade: grade);
        Assert.True(BulkUpdateRules.Matches(new BulkFilter { OrgUnitId = Unit, GradeId = grade }, a, "permanent"));
        Assert.False(BulkUpdateRules.Matches(new BulkFilter { OrgUnitId = Unit, GradeId = Guid.CreateVersion7() }, a, "permanent"));
        Assert.True(BulkUpdateRules.Matches(new BulkFilter { EmployeeType = "Permanent" }, a, "permanent"));
        Assert.False(BulkUpdateRules.Matches(new BulkFilter { EmployeeType = "contract" }, a, "permanent"));
        Assert.True(BulkUpdateRules.IsEmpty(new BulkFilter()));
        Assert.False(BulkUpdateRules.IsEmpty(new BulkFilter { BranchId = Branch }));
    }

    [Fact]
    public void FR_HRM_EMP_12_the_kinds_are_the_four_assignment_changes_and_a_batch_is_at_most_five_thousand_people()
    {
        Assert.Equal(["promotion", "demotion", "transfer", "grade_change"], BulkUpdateRules.Kinds);
        Assert.False(BulkUpdateRules.IsKind("acting"));
        Assert.False(BulkUpdateRules.IsKind("salary_revision")); // pay is never changed in bulk
        Assert.Equal(5000, BulkUpdateRules.MaxRows);
    }

    [Fact]
    public void S173a_M2_FR_HRM_EMP_12_a_rollback_puts_back_the_value_the_change_replaced_when_it_was_applied()
    {
        var applied = new DateTimeOffset(2026, 3, 5, 9, 0, 0, TimeSpan.Zero);

        // Bilal's title was "Officer" at the draft and "Team lead" when the batch was applied: the rollback restores "Team lead".
        Assert.Equal("Team lead", BulkUpdateRules.RestoreValue(applied, "Team lead", "Officer"));

        // An empty field replaced is put back as empty (a clear), never as the draft's value.
        Assert.Null(BulkUpdateRules.RestoreValue(applied, null, "Officer"));

        // An item applied before the replaced value was recorded falls back to the value seen at the draft.
        Assert.Equal("Officer", BulkUpdateRules.RestoreValue(null, null, "Officer"));
    }

    [Fact]
    public void S187b_FR_HRM_EMP_12_FR_HRM_PAY_01_the_pay_group_is_set_never_emptied_by_a_request_and_a_rollback_puts_none_back()
    {
        var field = BulkUpdateRules.FieldOf("payGroupId")!;
        var group = Guid.CreateVersion7();
        Assert.False(field.Clearable);
        Assert.Equal(group, BulkUpdateRules.Assignment(field, group.ToString("D"), clear: false).PayGroupId);
        Assert.Equal(group.ToString("D"), BulkUpdateRules.ValueOf(field, Values(payGroup: group)));
        Assert.Null(BulkUpdateRules.ValueOf(field, Values()));
        Assert.Equal(["payGroupId"], BulkUpdateRules.Restore(field, null)!.Clear);
        Assert.Equal(group, BulkUpdateRules.Restore(field, group.ToString("D"))!.PayGroupId);

        var without = new BulkFilter { WithoutPayGroup = true };
        Assert.False(BulkUpdateRules.IsEmpty(without));
        Assert.True(BulkUpdateRules.IsEmpty(new BulkFilter { WithoutPayGroup = false }));
        Assert.True(BulkUpdateRules.Matches(without, Values(), "permanent"));
        Assert.False(BulkUpdateRules.Matches(without, Values(payGroup: group), "permanent"));
    }
}
