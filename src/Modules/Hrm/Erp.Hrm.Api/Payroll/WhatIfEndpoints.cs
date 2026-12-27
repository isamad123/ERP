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
/// The what-if simulation endpoint of slice S1.75a (item 1, FR-HRM-PAY-36): <c>POST /api/hrm/pay/whatif</c> {runId | payPeriodId, changes, employmentIds?}, a run's stored snapshots
/// worked out with a change set in place: totals, components and the biggest movers, with the reasons; nothing written, nothing stored (a file only through the export centre, export type
/// <c>hrm.rpt_pay_whatif</c>). A POST because the change set is a body; it changes no state. Answers are as for the person endpoints; the service checks the permission, the
/// run's and the results' scope and the salary class, and writes the access log.
/// </summary>
public static class WhatIfEndpoints
{
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmWhatIfEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/api/hrm/pay/whatif", async (WhatIfInput body, IWhatIfService s, CancellationToken ct) =>
                PersonEndpoints.Answer(await s.SimulateAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView)
            .WithTags("hrm.pay_runs")
            .WithMetadata(new HrmEndpointMetadata("record_action", "hrm.pay_runs", WhatIfPermissions.Simulate), Payroll);
        return app;
    }
}
