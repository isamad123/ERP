using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Recruitment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
        Tag(app.MapGet(Base + "/people", async (Guid? companyId, string? search, IRequisitionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PeopleAsync(companyId, search, ct).ConfigureAwait(false))), "catalog", "hrm.requisitions", RecruitmentPermissions.RequisitionsManage); // G1 (R-3266)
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

        // What the forms offer, and the texts adverts and offers start from (G15, R-3533). The texts belong to the whole customer, so writing them asks the right for all companies.
        Tag(app.MapGet(Base + "/choices", async (IRecruitmentTemplates s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChoicesAsync(ct).ConfigureAwait(false))), "catalog", "hrm.requisitions", RecruitmentPermissions.RequisitionsRead);
        Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(app.MapGet(Base + "/templates", async (IRecruitmentTemplates s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(ct).ConfigureAwait(false))), RecruitmentPermissions.PipelinesManage), "catalog", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);
        Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(app.MapPost(Base + "/templates", async (RecruitmentTemplateWrite body, IRecruitmentTemplates s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), RecruitmentPermissions.PipelinesManage), "create", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);
        Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(app.MapPut(Base + "/templates/{id:guid}", async (Guid id, RecruitmentTemplateWrite body, IRecruitmentTemplates s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), RecruitmentPermissions.PipelinesManage), "record_action", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);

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
        // Part b (slice S1.66b): pipelines and the board, stage moves, resume suggestions and duplicates, interviews, scorecards, assessments, reference and background checks.
        Tag(app.MapGet(Base + "/pipelines", async (Guid? companyId, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.pipelines", "hrm.pipelines.read");
        Tag(app.MapGet(Base + "/pipelines/{id:guid}", async (Guid id, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.pipelines", "hrm.pipelines.read");
        Tag(app.MapPost(Base + "/pipelines", async (PipelineWrite body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);
        Tag(app.MapPut(Base + "/pipelines/{id:guid}", async (Guid id, PipelineWrite body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);
        Tag(app.MapPost(Base + "/pipelines/{id:guid}/archive", async (Guid id, RecruitmentAction body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ArchiveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.pipelines", RecruitmentPermissions.PipelinesManage);
        Tag(app.MapGet(Base + "/postings/{id:guid}/board", async (Guid id, Guid? stageId, int? page, int? pageSize, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BoardAsync(new BoardQuery(id, stageId, page ?? 1, pageSize ?? 25), ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsRead);
        Tag(app.MapPost(Base + "/applications/{id:guid}/move", async (Guid id, StageMove body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/reject", async (Guid id, StageReject body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RejectAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/withdraw", async (Guid id, RecruitmentAction body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/reopen", async (Guid id, RecruitmentAction body, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReopenAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapGet(Base + "/applications/{id:guid}/history", async (Guid id, IPipelineService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HistoryAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsRead);

        Tag(app.MapPost(Base + "/applications/{id:guid}/parse", async (Guid id, ICandidateTools s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ParseAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/parse/confirm", async (Guid id, ParsedConfirm body, ICandidateTools s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ConfirmParsedAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.ApplicationsManage);
        Tag(app.MapGet(Base + "/candidates/{id:guid}/duplicates", async (Guid id, ICandidateTools s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DuplicatesAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.candidates", RecruitmentPermissions.CandidatesRead);
        Tag(app.MapGet(Base + "/candidate-merges/preview", async (Guid sourceId, Guid targetId, ICandidateTools s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MergePreviewAsync(sourceId, targetId, ct).ConfigureAwait(false))), "record_action", "hrm.candidates", RecruitmentPermissions.CandidatesMerge);
        Tag(app.MapPost(Base + "/candidate-merges", async (MergeWrite body, ICandidateTools s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestMergeAsync(body, ct).ConfigureAwait(false))), "create", "hrm.candidates", RecruitmentPermissions.CandidatesMerge);

        Tag(app.MapGet(Base + "/interviews", async (Guid? applicationId, bool? mine, DateTimeOffset? from, DateTimeOffset? to, string? status, int? page, int? pageSize, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new InterviewQuery(applicationId, mine ?? false, from, to, status, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.interviews", RecruitmentPermissions.InterviewsRead);
        Tag(app.MapGet(Base + "/interviews/{id:guid}", async (Guid id, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsRead);
        Tag(app.MapGet(Base + "/interviews/{id:guid}/calendar", async (Guid id, IInterviewService s, CancellationToken ct) =>
        {
            var (result, ics) = await s.IcsAsync(id, ct).ConfigureAwait(false);
            return ics is null ? PersonEndpoints.Answer(result) : Results.File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8", "interview.ics");
        }), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsRead);
        Tag(app.MapGet(Base + "/interviews/availability", async (Guid applicationId, [FromQuery] Guid[] employments, DateTimeOffset from, DateTimeOffset to, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AvailabilityAsync(new AvailabilityQuery(applicationId, employments, from, to), ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/interviews", async (Guid id, InterviewWrite body, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ScheduleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsManage);
        Tag(app.MapPost(Base + "/interviews/{id:guid}/reschedule", async (Guid id, InterviewChange body, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RescheduleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsManage);
        Tag(app.MapPost(Base + "/interviews/{id:guid}/cancel", async (Guid id, RecruitmentAction body, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsManage);
        Tag(app.MapPost(Base + "/interviews/{id:guid}/complete", async (Guid id, RecruitmentAction body, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompleteAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.InterviewsManage);
        Tag(app.MapPost(Base + "/interviews/{id:guid}/respond", async (Guid id, PanelResponse body, IInterviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RespondAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.interviews", RecruitmentPermissions.ScorecardsSubmit);

        Tag(app.MapGet(Base + "/scorecard-templates", async (Guid? companyId, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TemplatesAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.scorecard_templates", "hrm.scorecard_templates.read");
        Tag(app.MapPost(Base + "/scorecard-templates", async (TemplateWrite body, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateTemplateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.scorecard_templates", RecruitmentPermissions.ScorecardTemplatesManage);
        Tag(app.MapPut(Base + "/scorecard-templates/{id:guid}", async (Guid id, TemplateWrite body, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateTemplateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.scorecard_templates", RecruitmentPermissions.ScorecardTemplatesManage);
        Tag(app.MapGet(Base + "/my/scorecards", async (string? status, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(status, ct).ConfigureAwait(false))), "catalog", "hrm.scorecards", RecruitmentPermissions.ScorecardsSubmit);
        Tag(app.MapGet(Base + "/scorecards/{id:guid}", async (Guid id, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.scorecards", RecruitmentPermissions.ScorecardsSubmit);
        Tag(app.MapPut(Base + "/scorecards/{id:guid}", async (Guid id, ScorecardWrite body, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.scorecards", RecruitmentPermissions.ScorecardsSubmit);
        Tag(app.MapPost(Base + "/scorecards/{id:guid}/submit", async (Guid id, ScorecardWrite body, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.scorecards", RecruitmentPermissions.ScorecardsSubmit);
        Tag(app.MapGet(Base + "/applications/{id:guid}/scorecards", async (Guid id, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.scorecards", RecruitmentPermissions.ScorecardsSubmit);
        Tag(app.MapGet(Base + "/postings/{id:guid}/compare", async (Guid id, [FromQuery] Guid[]? applications, IScorecardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompareAsync(new CompareQuery(id, applications), ct).ConfigureAwait(false))), "record_action", "hrm.scorecards", RecruitmentPermissions.ScorecardsReadAll);

        Tag(app.MapGet(Base + "/applications/{id:guid}/assessments", async (Guid id, IAssessmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.assessments", RecruitmentPermissions.AssessmentsRead);
        Tag(app.MapPost(Base + "/applications/{id:guid}/assessments", async (Guid id, AssessmentWrite body, IAssessmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.assessments", RecruitmentPermissions.AssessmentsManage);
        Tag(app.MapPost(Base + "/assessments/push", async (AssessmentPush body, IAssessmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PushAsync(body, ct).ConfigureAwait(false))).WithMetadata(new ApiClientEndpointMetadata(RecruitmentPermissions.AssessmentsPush)),
            "create", "hrm.assessments", RecruitmentPermissions.AssessmentsPush); // an assessment provider's connector holds an API key with this scope

        Tag(app.MapGet(Base + "/applications/{id:guid}/reference-checks", async (Guid id, IReferenceCheckService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.reference_checks", RecruitmentPermissions.ReferenceChecksManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/reference-consents", async (Guid id, ConsentRecord body, IReferenceCheckService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecordConsentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.reference_checks", RecruitmentPermissions.ReferenceChecksManage);
        Tag(app.MapPost(Base + "/applications/{id:guid}/reference-checks", async (Guid id, CheckWrite body, IReferenceCheckService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.reference_checks", RecruitmentPermissions.ReferenceChecksManage);
        Tag(app.MapPut(Base + "/reference-checks/{id:guid}", async (Guid id, CheckUpdate body, IReferenceCheckService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.reference_checks", RecruitmentPermissions.ReferenceChecksManage);
        Tag(app.MapPost(Base + "/reference-checks/{id:guid}/contact/reveal", async (Guid id, IReferenceCheckService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RevealContactAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.RegistrationReveal), "record_action", "hrm.reference_checks", RecruitmentPermissions.ReferenceChecksManage);

        // Offers, hires, talent pools and erasure (slice S1.66c; FR-HRM-REC-10 to -12, BR-12)
        Tag(app.MapGet(Base + "/offers", async (Guid? applicationId, string? status, int? page, int? pageSize, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new OfferQuery(applicationId, status, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))), "catalog", "hrm.offers", RecruitmentPermissions.OffersRead);
        Tag(app.MapGet(Base + "/applications/{id:guid}/pay-items", async (Guid id, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PayItemsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.applications", RecruitmentPermissions.OffersManage);
        Tag(app.MapGet(Base + "/offers/{id:guid}", async (Guid id, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersRead);
        Tag(app.MapPost(Base + "/offers", async (OfferWrite body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "create", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPut(Base + "/offers/{id:guid}", async (Guid id, OfferWrite body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/submit", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/send", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SendAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/withdraw", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/resend", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResendAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/new-version", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersManage);
        Tag(app.MapPost(Base + "/offers/{id:guid}/countersign", async (Guid id, OfferAction body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CountersignAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.offers", RecruitmentPermissions.OffersCountersign);
        Tag(app.MapGet(Base + "/offers/{id:guid}/hire", async (Guid id, Guid? employmentId, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HirePrefillAsync(id, employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.offers", RecruitmentPermissions.OffersHire);
        Tag(app.MapPost(Base + "/offers/{id:guid}/hire", async (Guid id, OfferHire body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HireAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.offers", RecruitmentPermissions.OffersHire);
        Tag(app.MapPost(Base + "/offers/{id:guid}/compensation", async (Guid id, OfferHire body, IOfferService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompensationAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.offers", RecruitmentPermissions.OffersHire);

        Tag(app.MapGet(Base + "/talent-pools", async (ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PoolsAsync(ct).ConfigureAwait(false))), "catalog", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsRead);
        Tag(app.MapPost(Base + "/talent-pools", async (TalentPoolWrite body, ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsManage);
        Tag(app.MapGet(Base + "/talent-pools/{id:guid}/members", async (Guid id, string? skill, string? role, string? location, int? page, int? pageSize, ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MembersAsync(id, new PoolSearch(id, skill, role, location, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))), "record_action", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsRead);
        Tag(app.MapPost(Base + "/talent-pools/{id:guid}/members", async (Guid id, PoolMemberWrite body, ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsManage);
        Tag(app.MapPost(Base + "/talent-pools/{id:guid}/members/{candidateId:guid}/remove", async (Guid id, Guid candidateId, OfferAction body, ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveAsync(id, candidateId, body, ct).ConfigureAwait(false))), "record_action", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsManage);
        Tag(app.MapGet(Base + "/talent-search", async (string? skill, string? role, string? location, int? page, int? pageSize, ITalentPoolService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SearchAsync(new PoolSearch(null, skill, role, location, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))), "catalog", "hrm.talent_pools", RecruitmentPermissions.TalentPoolsRead);
        Tag(app.MapPost(Base + "/candidates/{id:guid}/erase", async (Guid id, OfferAction body, ICandidateRetention s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EraseAsync(id, body?.Reason ?? string.Empty, ct).ConfigureAwait(false))), "record_action", "hrm.candidates", RecruitmentPermissions.CandidatesErase);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Recruitment);
}
