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
        [.. Documents.RecordFileRules.HandWritten, Documents.VaultAccess.PaperFields, Attendance.Location.LocationMapService.PositionFields, Tasks.TaskService.PointFields];
}
