using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Reports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Reports;

/// <summary>
/// The mobile administrator reports (slice S1.69d item 19; FR-HRM-RPT-07, spec 06a section 13A.3): <c>GET /api/hrm/mobile-reports/{code}?from&amp;to&amp;limit&amp;offset</c>, permission
/// <c>hrm.reports.mobile.read</c>, licensed with the HR core (R-1573: the add-on gate would hide the history of a customer whose add-on lapsed). The window is whole days; the answer is counts only.
/// </summary>
public static class MobileReportEndpoints
{
    private static readonly EntitlementMetadata Mobile = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmMobileReportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/api/hrm/mobile-reports/{code}", async (string code, DateOnly? from, DateOnly? to, int? limit, int? offset, IMobileReportService s, CancellationToken ct) =>
                PersonEndpoints.Answer(await s.RunAsync(code, new MobileReportQuery(from, to), limit, offset, ct).ConfigureAwait(false)))
            .WithTags(MobileReportPermissions.Resource)
            .WithMetadata(new HrmEndpointMetadata("catalog", MobileReportPermissions.Resource, MobileReportPermissions.Read), Mobile);
        return app;
    }
}
