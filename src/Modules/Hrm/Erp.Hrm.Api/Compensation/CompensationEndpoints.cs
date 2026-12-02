using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Compensation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Compensation;

/// <summary>
/// The compensation endpoints of slice S1.44a (FR-HRM-CMP-01, CMP-02, CMP-05, POS-06, GHR-06, FR-XM-32): salary bands and the compa-ratio report, increment cycles and
/// proposals, benefit plans, enrolments and claims. The generated reads of the tables stay; their generated writes are closed. Every amount is salary-class data.
/// </summary>
public static class CompensationEndpoints
{
    private static readonly EntitlementMetadata Compensation = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmCompensationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/comp/bands", async ([FromQuery] Guid companyId, [FromQuery] DateOnly? asOf, IBandService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, asOf, ct).ConfigureAwait(false))), "catalog", "hrm.salary_bands", CompensationPermissions.BandsRead);
        Tag(app.MapPost("/api/hrm/comp/bands", async (BandRequest body, IBandService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetAsync(body, ct).ConfigureAwait(false))), "create", "hrm.salary_bands", CompensationPermissions.BandsManage);
        Tag(app.MapGet("/api/hrm/comp/band-report", async ([FromQuery] Guid companyId, [FromQuery] Guid basisComponentId, [FromQuery] DateOnly? asOf, [FromQuery] Guid? gradeId, IBandService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(companyId, basisComponentId, asOf, gradeId, ct).ConfigureAwait(false))), "catalog", "hrm.salary_bands", CompensationPermissions.BandsRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.compensation").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Compensation);
}
