using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Payroll;

/// <summary>
/// The retroactive-difference endpoint of slice S1.39a (CR-112 S1.39a detail; Build item 5, GHR-04, GHR-06): <c>POST /api/hrm/pay/retro/preview</c>, one employee's
/// locked periods worked out again (with the facts as they stand, or with a proposed revision), per component: paid, should be, already adjusted and still owed;
/// nothing written. The adjustments themselves are read through the generated list <c>/api/hrm/retro-adjustments</c> (amounts with the salary class). Answers are as for
/// the person endpoints; the service checks the permission, the results scope and the salary class.
/// </summary>
public static class RetroEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmRetroEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/api/hrm/pay/retro/preview", async (RetroPreviewInput body, IRetroService s, CancellationToken ct) =>
                PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView)
            .WithTags("hrm.retro_adjustments")
            .WithMetadata(new HrmEndpointMetadata("record_action", "hrm.retro_adjustments", PayRunPermissions.ResultsRead), Payroll);
        return app;
    }
}
