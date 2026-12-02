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
            PersonEndpoints.Answer(await s.ReportAsync(companyId, basisComponentId, asOf, gradeId, ct).ConfigureAwait(false))), "record_action", "hrm.salary_bands", CompensationPermissions.BandsRead);

        // Increment cycles, proposals, review, approval and bulk application (CMP-02).
        Tag(app.MapGet("/api/hrm/comp/increment-cycles", async ([FromQuery] Guid companyId, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListCyclesAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.increment_cycles", CompensationPermissions.CyclesRead);
        Tag(app.MapGet("/api/hrm/comp/increment-cycles/{id:guid}", async (Guid id, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetCycleAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesRead);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles", async (IncrementCycleRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateCycleAsync(body, ct).ConfigureAwait(false))), "create", "hrm.increment_cycles", CompensationPermissions.CyclesCreate);
        Tag(app.MapPut("/api/hrm/comp/increment-cycles/{id:guid}", async (Guid id, IncrementCycleRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateCycleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/move", async (Guid id, MoveRequest body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MoveCycleAsync(id, body?.Action ?? string.Empty, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/generate", async (Guid id, GenerateRequest? body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAsync(id, body?.Preview == true, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesUpdate);
        Tag(app.MapGet("/api/hrm/comp/increment-cycles/{id:guid}/proposals", async (Guid id, [FromQuery] string? status, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposalsAsync(id, status, ct).ConfigureAwait(false))), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsRead);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/exception", async (Guid id, BudgetOverrun body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExceptionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesException);
        Tag(app.MapPost("/api/hrm/comp/increment-cycles/{id:guid}/apply", async (Guid id, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplyAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.increment_cycles", CompensationPermissions.CyclesApply);
        Tag(app.MapPost("/api/hrm/comp/increment-proposals/{id:guid}/recommend", async (Guid id, IncrementRecommendation body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecommendAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsUpdate);
        Tag(app.MapPost("/api/hrm/comp/increment-proposals/{id:guid}/review", async (Guid id, IncrementReview body, IIncrementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReviewAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.increment_proposals", CompensationPermissions.ProposalsReview);
        return app;
    }

    /// <summary>The action of a cycle move: open, review, reopen, finalize or close.</summary>
    public sealed record MoveRequest(string? Action);

    /// <summary>Preview only (nothing written) or make the proposals.</summary>
    public sealed record GenerateRequest(bool? Preview);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.compensation").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Compensation);
}
