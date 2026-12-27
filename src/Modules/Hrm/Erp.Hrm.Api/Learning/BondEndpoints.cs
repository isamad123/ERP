using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Learning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Learning;

/// <summary>
/// The training bond endpoints of slice S1.50b item 7 (FR-HRM-LND-06, FR-XM-29, FR-XM-32): enter a bond, see what leaving on a day would recover, ask for a waiver (decided by the
/// approval route <c>hrm.bond_waiver</c>). The generated reads of <c>/api/hrm/training-bonds</c> stay (data scope, salary class on amounts); their generated writes are closed.
/// Recovery on leaving happens only through the final settlement.
/// </summary>
public static class BondEndpoints
{
    private static readonly EntitlementMetadata Learning = new("hrm.learning", "hrm");

    public static IEndpointRouteBuilder MapHrmBondEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/learning/bonds", async (string? status, Guid? employmentId, int? limit, IBondService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(status, employmentId, limit, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.training_bonds", BondPermissions.Read);
        Tag(app.MapPost("/api/hrm/learning/bonds", async (BondInput body, IBondService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.training_bonds", BondPermissions.Manage);
        Tag(app.MapGet("/api/hrm/learning/bonds/{id:guid}/recovery", async (Guid id, DateOnly? lastWorkingDay, IBondService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecoveryAsync(id, lastWorkingDay, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.training_bonds", BondPermissions.Read);
        Tag(app.MapPost("/api/hrm/learning/bonds/{id:guid}/waiver-request", async (Guid id, BondWaiverInput body, IBondService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestWaiverAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.training_bonds", BondPermissions.Waive);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.learning").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Learning);
}
