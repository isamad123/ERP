using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Separations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Separations;

/// <summary>
/// The separation endpoints of slice S1.25b (FR-HRM-ONB-03, -06, -12, -13, -14, FR-XM-29): the employee's own resignation page (<c>/api/hrm/my/separation</c>, <c>/api/hrm/separations</c> to submit),
/// HR's list, detail, exit data, letters and held withdrawal, the alumni list, an employment's clearance (the open items of a leaver), and the probation outcome (<c>/api/hrm/probations</c>).
/// The generated writes of <c>hrm.separations</c> and <c>hrm.probation_records</c> are closed. Answers are as for the person endpoints.
/// </summary>
public static class SeparationEndpoints
{
    private const string Separations = "hrm.separations";
    private const string Probations = "hrm.probation_records";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmSeparationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/separation-catalogue", async (ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(ct).ConfigureAwait(false))), "catalog", Separations, SeparationPermissions.Submit);
        Tag(app.MapGet("/api/hrm/my/separation", async (ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))), "catalog", Separations, SeparationPermissions.Submit);
        Tag(app.MapGet("/api/hrm/me/exit", async ([FromQuery] DateOnly? lastDay, IMyExitService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(lastDay, ct).ConfigureAwait(false))), "catalog", Separations, SeparationPermissions.Submit); // S1.71c (MOB-150)
        Tag(app.MapGet("/api/hrm/separations", async ([AsParameters] SeparationParameters q, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new SeparationQuery(q.Status, q.Kind, q.EmploymentId, false, false, q.Search, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))), "catalog", Separations, SeparationPermissions.Read);
        Tag(app.MapGet("/api/hrm/alumni", async ([AsParameters] SeparationParameters q, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new SeparationQuery(null, q.Kind, q.EmploymentId, false, true, q.Search, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))), "catalog", Separations, SeparationPermissions.ExitData);
        Tag(app.MapGet("/api/hrm/separations/{id:guid}", async (Guid id, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", Separations, SeparationPermissions.Read);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/clearance", async (Guid id, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ClearanceAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.employments", SeparationPermissions.Read);
        Tag(app.MapPost("/api/hrm/separations", async (SeparationRequest body, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(body, ct).ConfigureAwait(false))), "create", Separations, SeparationPermissions.Submit);
        Tag(app.MapPost("/api/hrm/separations/{id:guid}/reverse", async (Guid id, SeparationDecision body, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReverseAsync(id, body, ct).ConfigureAwait(false))), "record_action", Separations, SeparationPermissions.Reverse);
        Tag(app.MapPut("/api/hrm/separations/{id:guid}/exit-data", async (Guid id, ExitDataWrite body, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExitDataAsync(id, body, ct).ConfigureAwait(false))), "record_action", Separations, SeparationPermissions.ExitData);
        Tag(app.MapPost("/api/hrm/separations/{id:guid}/letters/{letterType}", async (Guid id, string letterType, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftLetterAsync(id, letterType, ct).ConfigureAwait(false))), "record_action", Separations, SeparationPermissions.Read);

        // G24 (R-3864): HR ends the limited sign-in of somebody who left at once.
        Tag(app.MapPost("/api/hrm/separations/{id:guid}/end-sign-in", async (Guid id, ISeparationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndSignInAsync(id, ct).ConfigureAwait(false))), "record_action", Separations, SeparationPermissions.Record);

        Tag(app.MapGet("/api/hrm/probations", async ([AsParameters] ProbationParameters q, IProbationReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new ProbationQuery(q.Status, q.Waiting ?? false, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))), "catalog", Probations, SeparationPermissions.ProbationRead);
        Tag(app.MapPost("/api/hrm/probations/{id:guid}/proposal", async (Guid id, ProbationProposal body, IProbationReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposeAsync(id, body, ct).ConfigureAwait(false))), "record_action", Probations, SeparationPermissions.ProbationPropose);
        // G30 (FR-HRM-ONB-12): the form of the review, where the probation policy names one.
        Tag(app.MapGet("/api/hrm/probations/{id:guid}/review-form", async (Guid id, IProbationReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.FormAsync(id, ct).ConfigureAwait(false))), "record_action", Probations, SeparationPermissions.ProbationRead);
        Tag(app.MapPost("/api/hrm/probations/{id:guid}/review-form", async (Guid id, bool? anew, IProbationReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StartFormAsync(id, anew ?? false, ct).ConfigureAwait(false))), "record_action", Probations, SeparationPermissions.ProbationPropose);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);

    /// <summary>The query of the separation and alumni lists.</summary>
    public sealed class SeparationParameters
    {
        public string? Status { get; init; }

        public string? Kind { get; init; }

        public Guid? EmploymentId { get; init; }

        public string? Search { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }

    /// <summary>The query of the probation list: <c>waiting</c> lists only those whose proposal waits for HR's sign-off.</summary>
    public sealed class ProbationParameters
    {
        public string? Status { get; init; }

        public bool? Waiting { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }
}
