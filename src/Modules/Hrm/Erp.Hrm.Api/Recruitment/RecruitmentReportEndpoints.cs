using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Recruitment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Recruitment;

/// <summary>
/// The recruitment analytics, the typed costs of hiring and the employee's internal postings (slice S1.66d items 21 and 22; FR-HRM-REC-14, -15, MOB-110, -111). The reports are under
/// <c>/api/hrm/recruitment/reports/{code}</c>; the costs under a requisition; the internal postings of the signed-in employee under <c>/api/hrm/me</c>, the address S1.71b's phone screens call.
/// Every one checks its permission in the service; the user is the token's, nothing takes an employee or company id from input.
/// </summary>
public static class RecruitmentReportEndpoints
{
    private const string Base = "/api/hrm/recruitment";
    private static readonly EntitlementMetadata Recruitment = new(RecruitmentNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmRecruitmentReportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet(Base + "/reports/{code}", async (string code, Guid? companyId, Guid? unitId, Guid? requisitionId, DateOnly? from, DateOnly? to, int? limit, int? offset, IRecruitmentReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RunAsync(code, new RecruitmentReportQuery(companyId, unitId, requisitionId, from, to), limit, offset, ct).ConfigureAwait(false))),
            "catalog", "hrm.recruitment_reports", RecruitmentPermissions.RecruitmentReportsRead);
        Tag(app.MapGet(Base + "/requisitions/{id:guid}/costs", async (Guid id, IRequisitionCostService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.requisition_costs", RecruitmentPermissions.RecruitmentReportsRead);
        Tag(app.MapPost(Base + "/requisitions/{id:guid}/costs", async (Guid id, RequisitionCostWrite body, IRequisitionCostService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.requisition_costs", RecruitmentPermissions.RequisitionCostsManage);
        Tag(app.MapPost(Base + "/requisitions/{id:guid}/costs/{costId:guid}/remove", async (Guid id, Guid costId, IRequisitionCostService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveAsync(id, costId, ct).ConfigureAwait(false))), "record_action", "hrm.requisition_costs", RecruitmentPermissions.RequisitionCostsManage);

        Tag(app.MapGet("/api/hrm/me/internal-jobs", async (int? page, int? pageSize, IInternalJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(page ?? 1, pageSize ?? 50, ct).ConfigureAwait(false))), "catalog", "hrm.internal_jobs", RecruitmentPermissions.InternalJobsRead);
        Tag(app.MapGet("/api/hrm/me/internal-jobs/{id:guid}", async (Guid id, IInternalJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.internal_jobs", RecruitmentPermissions.InternalJobsRead);
        Tag(app.MapPost("/api/hrm/me/internal-jobs/{id:guid}/apply", async (Guid id, InternalApplyRequest body, IInternalJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplyAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.internal_jobs", RecruitmentPermissions.InternalJobsApply);
        Tag(app.MapGet("/api/hrm/me/internal-applications", async (IInternalJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))), "catalog", "hrm.internal_jobs", RecruitmentPermissions.InternalJobsRead);
        Tag(app.MapPost("/api/hrm/me/internal-applications/{id:guid}/withdraw", async (Guid id, IInternalJobService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.internal_jobs", RecruitmentPermissions.InternalJobsApply);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Recruitment);
}
