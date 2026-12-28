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

    public static IReadOnlyList<Erp.BuildingBlocks.Application.Security.ResourceAccess> All { get; } =
    [
        new(PayTraceResource, PayTrace, true, (sp, filter, limit, ct) => ScopePreviewQuery.RunAsync(sp.GetRequiredService<HrmDbContext>(), filter, PayResultAccess.Scope, limit, ct)),
        // S1.84b (re-check S1.84 N2): the position of a work-time trail, whose resource is the permission's own (hrm.trails.read_person, R-1948) and no table.
        new(Trails.TrailViews.PositionFields.Resource, Trails.TrailViews.PositionFields, true, (sp, filter, limit, ct) => ScopePreviewQuery.RunAsync(sp.GetRequiredService<HrmDbContext>(), filter, Trails.TrailScopes.People, limit, ct)),
    ];

    /// <summary>
    /// Every other field a service made by hand and asks field rules about (review S1.84 M2): both hosts join them to their resource's fields, so a rule may name them and
    /// nobody opens for others what is closed to them. A new one is added here (architecture test <c>HandWrittenFieldTests</c>).
    /// </summary>
    public static IReadOnlyList<FieldCatalog> HandWritten { get; } =
        [.. Documents.RecordFileRules.HandWritten, Documents.VaultAccess.PaperFields, Attendance.Location.LocationMapService.PositionFields, Tasks.TaskService.PointFields];

    /// <summary>
    /// The fields that keep a copy of a person's job or of a post (R-3202): the class a customer gives the original holds for them. A new column that stores such a value for a person to read is added here.
    /// </summary>
    public static FieldCopies Copies { get; } = new(
    [
        // A bulk change stores the value of the one field it changes, before and after, and the filter that found the people.
        .. Application.Employments.BulkUpdateRules.Fields.Select(f => f.Code).SelectMany(c => new[] { "old_value", "new_value", "replaced_value" }.Select(copy => new FieldCopy(Job, c, "hrm.bulk_update_items", copy))
            .Concat(new[] { "new_value", "selection" }.Select(copy => new FieldCopy(Job, c, "hrm.bulk_updates", copy)))),
        new(Job, "grade_id", "hrm.strength_exceptions", "grade_id"),
        new(Post, "budgeted_fte", "hrm.restructure_steps", "plan"),
        new(Post, "title", "hrm.restructure_steps", "plan"),
        new(Post, "grade_id", "hrm.restructure_steps", "plan"),
        new(Post, "budgeted_fte", "hrm.requisitions", "budget_check"),
        new(Job, "fte", "hrm.requisitions", "budget_check"),
    ]);

    private const string Job = "hrm.employment_assignments";
    private const string Post = "hrm.positions";
}
