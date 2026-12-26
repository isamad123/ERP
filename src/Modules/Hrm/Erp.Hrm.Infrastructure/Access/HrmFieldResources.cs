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
    ];

    /// <summary>
    /// Every other field a service made by hand and asks field rules about (slice S1.84b, R-2291): giving or changing a role compares these too, so a role that shows the files of a
    /// record, a sealed paper or a position is given only by somebody who sees them. A new one is added here (architecture test <c>HandWrittenFieldTests</c>).
    /// </summary>
    public static IReadOnlyList<FieldCatalog> HandWritten { get; } =
        [.. Documents.RecordFileRules.All, Documents.VaultAccess.PaperFields, Attendance.Location.LocationMapService.PositionFields, Tasks.TaskService.PointFields, Trails.TrailViews.PositionFields];
}
