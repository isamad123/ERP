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
/// The staff recruitment endpoints of slice S1.66a under <c>/api/hrm/recruitment</c> (FR-HRM-REC-01 to -04): requisitions, postings and their questions,
/// candidates and applications. Every one checks its permission and the data scope in the service; answers are as for the person endpoints.
/// </summary>
public static class RecruitmentEndpoints
{
    private const string Base = "/api/hrm/recruitment";
    private static readonly EntitlementMetadata Recruitment = new(RecruitmentNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmRecruitmentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Requisitions
        Tag(app.MapGet(Base + "/requisitions", async (Guid? companyId, string? status, int? page, int? pageSize, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new RequisitionQuery(companyId, status, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.requisitions", RecruitmentPermissions.RequisitionsRead);
        Tag(app.MapGet(Base + "/requisitions/{id:guid}", async (Guid id, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsRead);
        Tag(app.MapPost(Base + "/requisitions", async (RequisitionWrite body, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage);
        Tag(app.MapPut(Base + "/requisitions/{id:guid}", async (Guid id, RequisitionWrite body, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage);
        Tag(app.MapGet(Base + "/requisitions/{id:guid}/check", async (Guid id, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CheckAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsRead);
        Tag(app.MapPost(Base + "/requisitions/{id:guid}/submit", async (Guid id, RequisitionSubmit body, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage);
        Tag(app.MapPost(Base + "/requisitions/{id:guid}/cancel", async (Guid id, RecruitmentAction body, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage);
        Tag(app.MapPost(Base + "/requisitions/{id:guid}/close", async (Guid id, RecruitmentAction body, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage);

        // Postings and screening questions
        Tag(app.MapGet(Base + "/postings", async (Guid? companyId, Guid? requisitionId, string? status, int? page, int? pageSize, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new PostingQuery(companyId, requisitionId, status, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.job_postings", RecruitmentPermissions.PostingsRead);
        Tag(app.MapGet(Base + "/postings/{id:guid}", async (Guid id, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsRead);
        Tag(app.MapPost(Base + "/postings", async (PostingWrite body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.job_postings", RecruitmentPermissions.PostingsManage);
        Tag(app.MapPut(Base + "/postings/{id:guid}", async (Guid id, PostingWrite body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsManage);
        Tag(app.MapPut(Base + "/postings/{id:guid}/questions", async (Guid id, QuestionsWrite body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetQuestionsAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsManage);
        Tag(app.MapPost(Base + "/postings/{id:guid}/publish", async (Guid id, RecruitmentAction body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsManage);
        Tag(app.MapPost(Base + "/postings/{id:guid}/unpublish", async (Guid id, RecruitmentAction body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UnpublishAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsManage);
        Tag(app.MapPost(Base + "/postings/{id:guid}/close", async (Guid id, RecruitmentAction body, IPostingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.job_postings", RecruitmentPermissions.PostingsManage);

        // Candidates and applications
        Tag(app.MapGet(Base + "/candidates", async (Guid? companyId, Guid? postingId, string? search, int? page, int? pageSize, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CandidatesAsync(new CandidateQuery(companyId, postingId, search, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.candidates", RecruitmentPermissions.CandidatesRead);
        Tag(app.MapGet(Base + "/candidates/{id:guid}", async (Guid id, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CandidateAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.candidates", RecruitmentPermissions.CandidatesRead);
        Tag(app.MapPost(Base + "/candidates/{id:guid}/national-id/reveal", async (Guid id, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RevealIdAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.RegistrationReveal), "record_action", "hrm.candidates", RecruitmentPermissions.CandidatesRevealId); // review S1.66 M4: an identifier in full, gated as a registration number is
        Tag(app.MapGet(Base + "/applications", async (Guid? companyId, Guid? postingId, string? status, bool? reviewNeeded, int? page, int? pageSize, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplicationsAsync(new ApplicationQuery(companyId, postingId, status, reviewNeeded, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.applications", RecruitmentPermissions.ApplicationsRead);
        Tag(app.MapGet(Base + "/applications/{id:guid}", async (Guid id, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplicationAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsRead);
        Tag(app.MapPost(Base + "/applications/{id:guid}/review", async (Guid id, ApplicationReview body, ICandidateService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReviewAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Recruitment);
}
