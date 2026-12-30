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
            PersonEndpoints.Answer(await s.ReportAsync(companyId, basisComponentId, asOf, gradeId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.salary_bands", CompensationPermissions.BandsRead);

        // Increment cycles, proposals, review, approval and bulk application (CMP-02).
        Tag(app.MapGet("/api/hrm/comp/increment-cycles", async ([FromQuery] Guid companyId, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListCyclesAsync(companyId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.increment_cycles", CompensationPermissions.CyclesRead);
        Tag(app.MapGet("/api/hrm/comp/increment-cycles/{id:guid}", async (Guid id, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetCycleAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesRead);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles", async (IncrementCycleRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateCycleAsync(body, ct).ConfigureAwait(false))), "create", "hrm.increment_cycles", CompensationPermissions.CyclesCreate);
        Tag(app.MapPut("/api/hrm/comp/increment-cycles/{id:guid}", async (Guid id, IncrementCycleRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateCycleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/move", async (Guid id, MoveRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveCycleAsync(id, body?.Action ?? string.Empty, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/generate", async (Guid id, GenerateRequest? body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(id, body?.Preview == true, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapGet("/api/hrm/comp/increment-cycles/{id:guid}/proposals", async (Guid id, [FromQuery] string? status, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposalsAsync(id, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsRead);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/exception", async (Guid id, BudgetOverrun body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExceptionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesException);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/apply", async (Guid id, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplyAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesApply);
        Tag(app.MapPost("/api/hrm/comp/increment-proposals/{id:guid}/recommend", async (Guid id, IncrementRecommendation body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecommendAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-proposals/{id:guid}/review", async (Guid id, IncrementReview body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReviewAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsReview);

        // Benefits (CMP-05): plans, enrolments with dependants, claims; the premium is taken from pay by the payroll input provider "benefits".
        Tag(app.MapGet("/api/hrm/comp/benefit-plans", async ([FromQuery] Guid companyId, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PlansAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.benefit_plans", CompensationPermissions.PlansRead);
        Tag(app.MapPost("/api/hrm/comp/benefit-plans", async (BenefitPlanRequest body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreatePlanAsync(body, ct).ConfigureAwait(false))), "create", "hrm.benefit_plans", CompensationPermissions.PlansCreate);
        Tag(app.MapPut("/api/hrm/comp/benefit-plans/{id:guid}", async (Guid id, BenefitPlanRequest body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdatePlanAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_plans", CompensationPermissions.PlansUpdate);
        Tag(app.MapGet("/api/hrm/comp/benefit-enrollments", async ([FromQuery] Guid companyId, [FromQuery] Guid? employmentId, [FromQuery] Guid? planId, [FromQuery] DateOnly? asOf, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EnrollmentsAsync(companyId, employmentId, planId, asOf, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.benefit_enrollments", CompensationPermissions.EnrollmentsRead);
        Tag(app.MapPost("/api/hrm/comp/benefit-enrollments", async (BenefitEnrollmentRequest body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EnrollAsync(body, ct).ConfigureAwait(false))), "create", "hrm.benefit_enrollments", CompensationPermissions.EnrollmentsCreate);
        Tag(app.MapPost("/api/hrm/comp/benefit-enrollments/{id:guid}/change", async (Guid id, BenefitEnrollmentRequest body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeEnrollmentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_enrollments", CompensationPermissions.EnrollmentsCreate);
        Tag(app.MapPost("/api/hrm/comp/benefit-enrollments/{id:guid}/end", async (Guid id, BenefitEnrollmentEnd body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndEnrollmentAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_enrollments", CompensationPermissions.EnrollmentsUpdate);
        Tag(app.MapGet("/api/hrm/comp/benefit-claims", async ([FromQuery] Guid companyId, [FromQuery] Guid? employmentId, [FromQuery] string? status, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClaimsAsync(companyId, employmentId, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.benefit_claims", CompensationPermissions.ClaimsRead);
        Tag(app.MapPost("/api/hrm/comp/benefit-claims", async (BenefitClaimRequest body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitClaimAsync(body, ct).ConfigureAwait(false))), "create", "hrm.benefit_claims", CompensationPermissions.ClaimsCreate);
        Tag(app.MapPost("/api/hrm/comp/benefit-claims/{id:guid}/decide", async (Guid id, BenefitClaimDecision body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideClaimAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_claims", CompensationPermissions.ClaimsDecide);
        Tag(app.MapPost("/api/hrm/comp/benefit-claims/{id:guid}/paid", async (Guid id, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MarkClaimPaidAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_claims", CompensationPermissions.ClaimsUpdate);
        Tag(app.MapPost("/api/hrm/comp/benefit-claims/{id:guid}/payment", async (Guid id, BenefitClaimMove body, IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveClaimAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.benefit_claims", CompensationPermissions.ClaimsUpdate);
        Tag(app.MapGet("/api/hrm/my/benefits", async (IBenefitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", "hrm.benefit_enrollments", CompensationPermissions.EnrollmentsRead); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone

        // Allowances and perquisites by employee and type (CMP-03); salary class, access-logged; exported as hrm.rpt_comp_allowances.
        Tag(app.MapGet("/api/hrm/comp/allowance-report", async ([AsParameters] AllowanceReportQuery query, IAllowanceReportService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(query, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", "hrm.compensation_lines", CompensationPermissions.AllowancesRead);
        return app;
    }

    /// <summary>The action of a cycle move: open, review, reopen, finalize or close.</summary>
    public sealed record MoveRequest(string? Action);

    /// <summary>Preview only (nothing written) or make the proposals.</summary>
    public sealed record GenerateRequest(bool? Preview);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.compensation").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Compensation);
}
