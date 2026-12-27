using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Performance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Performance;

/// <summary>
/// The endpoints of slice S1.73c (FR-HRM-PRF-05 to PRF-08) and S1.73d (FR-HRM-WFP-01, WFP-02): calibration with its distribution, the 9-box grid, continuous feedback, one-on-ones, improvement plans, headcount
/// plans and succession. Every route names its permission; the services apply the data scope, the person's own rows and the rule that nobody decides about themself. A calibration or a plan waiting for a
/// second person answers 202 or 201 with its id.
/// </summary>
public static class TalentEndpoints
{
    private static readonly EntitlementMetadata Performance = new("hrm.performance", "hrm");
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmTalentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/calibration", async (Guid id, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CalibrationAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.calibration_adjustments", TalentPermissions.Calibrate);
        Tag(app.MapPut("/api/hrm/performance/cycles/{id:guid}/calibration/guideline", async (Guid id, GuidelineInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetGuidelineAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.calibration_adjustments", TalentPermissions.Calibrate);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/calibration/adjustments", async (Guid id, CalibrationProposeInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposeAdjustmentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.calibration_adjustments", TalentPermissions.Calibrate);

        Tag(app.MapPut("/api/hrm/performance/cycles/{id:guid}/talent-grid/rules", async (Guid id, GridRulesInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetGridRulesAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.talent_placements", TalentPermissions.Grid);
        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/talent-grid", async (Guid id, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GridAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.talent_placements", TalentPermissions.Grid);
        Tag(app.MapPut("/api/hrm/performance/cycles/{id:guid}/talent-grid/{employmentId:guid}", async (Guid id, Guid employmentId, GridPlacementInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlaceAsync(id, employmentId, body, ct).ConfigureAwait(false))), "record_action", "hrm.talent_placements", TalentPermissions.Grid);

        Tag(app.MapPost("/api/hrm/feedback", async (FeedbackInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GiveFeedbackAsync(body, ct).ConfigureAwait(false))), "record_action", "hrm.feedback_entries", TalentPermissions.Feedback);
        Tag(app.MapGet("/api/hrm/my/feedback", async (string? direction, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyFeedbackAsync(direction, ct).ConfigureAwait(false))), "catalog", "hrm.feedback_entries", TalentPermissions.Feedback);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/feedback", async (Guid id, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.FeedbackOfAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.feedback_entries", TalentPermissions.FeedbackTeam);

        Tag(app.MapPost("/api/hrm/check-ins", async (CheckInInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlanCheckInAsync(body, ct).ConfigureAwait(false))), "record_action", "hrm.check_ins", TalentPermissions.CheckIns);
        Tag(app.MapPost("/api/hrm/check-ins/{id:guid}/change", async (Guid id, CheckInChangeInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeCheckInAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.check_ins", TalentPermissions.CheckIns);
        Tag(app.MapGet("/api/hrm/my/check-ins", async (ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyCheckInsAsync(ct).ConfigureAwait(false))), "catalog", "hrm.check_ins", TalentPermissions.CheckIns);

        Tag(app.MapPost("/api/hrm/improvement-plans", async (ImprovementPlanInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftPlanAsync(body, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansManage);
        Tag(app.MapGet("/api/hrm/improvement-plans", async (Guid? employmentId, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlansAsync(employmentId, ct).ConfigureAwait(false))), "catalog", "hrm.improvement_plans", TalentPermissions.PlansManage);
        Tag(app.MapGet("/api/hrm/my/improvement-plans", async (ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyPlansAsync(ct).ConfigureAwait(false))), "catalog", "hrm.improvement_plans", TalentPermissions.PlansReadOwn);
        Tag(app.MapPost("/api/hrm/improvement-plans/{id:guid}/items", async (Guid id, PlanItemInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddPlanItemAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansManage);
        Tag(app.MapPost("/api/hrm/improvement-plans/items/{id:guid}/result", async (Guid id, PlanItemResultInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResultOfItemAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansManage);
        Tag(app.MapPost("/api/hrm/improvement-plans/{id:guid}/activate", async (Guid id, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActivatePlanAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansOversee);
        Tag(app.MapPost("/api/hrm/improvement-plans/{id:guid}/close", async (Guid id, PlanOutcomeInput body, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClosePlanAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansOversee);
        Tag(app.MapPost("/api/hrm/improvement-plans/{id:guid}/cancel", async (Guid id, ITalentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelPlanAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.improvement_plans", TalentPermissions.PlansOversee);

        // S1.73d: headcount plans and succession.
        TagCore(app.MapGet("/api/hrm/planning/headcount-plans", async (Guid? orgUnitId, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlansAsync(orgUnitId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.headcount_plans", "hrm.headcount_plans.read");
        TagCore(app.MapPost("/api/hrm/planning/headcount-plans", async (HeadcountPlanInput body, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftAsync(body, ct).ConfigureAwait(false))), "record_action", "hrm.headcount_plans", PlanningPermissions.PlansManage);
        TagCore(app.MapGet("/api/hrm/planning/headcount-plans/{id:guid}", async (Guid id, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlanAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.headcount_plans", "hrm.headcount_plans.read");
        TagCore(app.MapPut("/api/hrm/planning/headcount-plans/{id:guid}/lines", async (Guid id, List<HeadcountLineInput> body, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReplaceLinesAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.headcount_plans", PlanningPermissions.PlansManage);
        TagCore(app.MapPost("/api/hrm/planning/headcount-plans/{id:guid}/approve", async (Guid id, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApproveAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.headcount_plans", PlanningPermissions.PlansApprove);
        TagCore(app.MapPost("/api/hrm/planning/headcount-plans/{id:guid}/cancel", async (Guid id, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.headcount_plans", PlanningPermissions.PlansManage);

        TagCore(app.MapGet("/api/hrm/planning/succession", async (IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SuccessionAsync(ct).ConfigureAwait(false))), "catalog", "hrm.succession_candidates", PlanningPermissions.SuccessionRead);
        TagCore(app.MapPost("/api/hrm/planning/succession/successors", async (SuccessorInput body, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NameSuccessorAsync(body, ct).ConfigureAwait(false))), "record_action", "hrm.succession_candidates", PlanningPermissions.SuccessionManage);
        TagCore(app.MapPost("/api/hrm/planning/succession/successors/{id:guid}/withdraw", async (Guid id, IPlanningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawSuccessorAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.succession_candidates", PlanningPermissions.SuccessionManage);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.performance").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Performance);

    private static void TagCore(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.planning").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
