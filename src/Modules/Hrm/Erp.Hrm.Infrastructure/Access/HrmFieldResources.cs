using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// The resources of field security that no generated table gives (slice S1.84a, R-2282; R-614): both hosts register them beside <see cref="HrmResourceCatalog"/>, so the role console lists their
/// fields, a rule may name them and "a rule opens a field only as far as one's own access" covers them.
/// </summary>
public static class HrmFieldResources
{
    /// <summary>The resource of the permission <c>hrm.pay.trace.read</c>: the calculation trace of a pay result (<c>hrm.pay_traces.trace</c>, class restricted in the data design).</summary>
    public const string PayTraceResource = "hrm.pay.trace";

    public const string PayTraceField = "trace";

    /// <summary>The trace as a field. Its table has no key of its own: a trace belongs to its pay result, whose data scope covers it.</summary>
    public static FieldCatalog PayTrace { get; } = new(PayTraceResource, [new FieldInfo(PayTraceField, "Trace", "restricted")]);

    public const string HrLettersField = "hr_letters";

    /// <summary>
    /// The letters of a type that states no salary (a warning, a certificate of experience) as one field of the table (G9, R-3526): a role that makes letters shows it unless its field rules hide it, as those of the
    /// shipped payroll roles do, which hold the rights for the letters that state a salary.
    /// </summary>
    public static FieldCatalog HrLetters { get; } = new(EmployeeLetterAccess.Fields.Resource, [new FieldInfo(HrLettersField, "HrLetters", null)]);

    /// <summary>The gross of one's own salary history (R-3265): the resource of the permission <c>hrm.pay.salary_history.read_own</c>, over the rows of <c>hrm.compensation_assignments</c>.</summary>
    public static FieldCatalog SalaryHistory { get; } = new("hrm.pay.salary_history", [new FieldInfo("gross_amount", "GrossAmount", "salary")]);

    public static IReadOnlyList<Erp.BuildingBlocks.Application.Security.ResourceAccess> All { get; } =
    [
        new(SalaryHistory.Resource, SalaryHistory, true, (sp, filter, limit, ct) => ScopePreviewQuery.RunAsync(sp.GetRequiredService<HrmDbContext>(), filter, CompensationAssignmentAccess.Scope, limit, ct)),
        new(PayTraceResource, PayTrace, true, (sp, filter, limit, ct) => ScopePreviewQuery.RunAsync(sp.GetRequiredService<HrmDbContext>(), filter, PayResultAccess.Scope, limit, ct)),
        // S1.84b (re-check S1.84 N2): the position of a work-time trail, whose resource is the permission's own (hrm.trails.read_person, R-1948) and no table.
        new(Trails.TrailViews.PositionFields.Resource, Trails.TrailViews.PositionFields, true, (sp, filter, limit, ct) => ScopePreviewQuery.RunAsync(sp.GetRequiredService<HrmDbContext>(), filter, Trails.TrailScopes.People, limit, ct)),
    ];

    /// <summary>
    /// Every other field a service made by hand and asks field rules about (review S1.84 M2): both hosts join them to their resource's fields, so a rule may name them and
    /// nobody opens for others what is closed to them. A new one is added here (architecture test <c>HandWrittenFieldTests</c>).
    /// </summary>
    public static IReadOnlyList<FieldCatalog> HandWritten { get; } =
        [.. Documents.RecordFileRules.HandWritten, Documents.VaultAccess.PaperFields, Attendance.Location.LocationMapService.PositionFields, Tasks.TaskService.PointFields, HrLetters];

    private const string Job = "hrm.employment_assignments";
    private const string Post = "hrm.positions";
    private static readonly string[] BulkValues = ["old_value", "new_value", "replaced_value"];
    private static readonly string[] BulkFields = [.. Application.Employments.BulkUpdateRules.Fields.Select(f => f.Code)];

    /// <summary>
    /// The fields that keep a copy of a person's job or of a post (R-3202): the class a customer gives the original holds for them. A new column that stores such a value for a person to read is added here.
    /// </summary>
    public static FieldCopies Copies { get; } = new(
    [
        // A bulk change stores the value of the one field it changes, before and after, and the filter that found the people. The rows are judged by the field each changes (ByRow).
        .. BulkFields.SelectMany(c => BulkValues.Select(copy => new FieldCopy(Job, c, "hrm.bulk_update_items", copy)).Append(new FieldCopy(Job, c, "hrm.bulk_updates", "new_value"))),
        .. new[] { "org_unit_id", "branch_id", "location_id", "position_id", "grade_id", "manager_employment_id", "pay_group_id" }.Select(c => new FieldCopy(Job, c, "hrm.bulk_updates", "selection")),
        new(Job, "grade_id", "hrm.strength_exceptions", "grade_id"),
        new(Post, "budgeted_fte", "hrm.restructure_steps", "plan"),
        new(Post, "title", "hrm.restructure_steps", "plan"),
        new(Post, "grade_id", "hrm.restructure_steps", "plan"),
        new("hrm.scorecards", "overall", "hrm.applications", "score_summary"),
        new("hrm.scorecard_scores", "rating", "hrm.applications", "score_summary"),
        new(Post, "budgeted_fte", "hrm.requisitions", "budget_check"),
        new(Job, "fte", "hrm.requisitions", "budget_check"),
    ])
    {
        ByRow =
        [
            new("hrm.bulk_updates", ["new_value"], Job, (codes, _) => (System.Linq.Expressions.Expression<Func<Domain.Generated.BulkUpdate, bool>>)(b => codes.Contains(b.FieldCode))),
            new("hrm.bulk_update_items", BulkValues, Job, (codes, source) => (System.Linq.Expressions.Expression<Func<Domain.Generated.BulkUpdateItem, bool>>)(
                i => source.Rows<Domain.Generated.BulkUpdate>().Any(b => b.Id == i.BulkUpdateId && codes.Contains(b.FieldCode)))),
        ],
    };

}
