using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Privacy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Privacy;

/// <summary>
/// The privacy tool endpoints of slice S1.53a (GHR-05, FR-HRM-PRV-04, PRV-10): the data categories with their retention periods, the plan of an erasure, registering a
/// request (approved by a second person through <c>hrm.privacy_request</c> or <c>hrm.erasure_approval</c>) and completing an approved one. The generated reads of
/// <c>/api/hrm/privacy-requests</c> list and show requests (data scope); their generated writes are closed. A waiting request is withdrawn through
/// <c>/api/wf/instances/{id}/withdraw</c>.
/// </summary>
public static class PrivacyEndpoints
{
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmPrivacyEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapGet("/api/hrm/privacy/categories", async (Guid? companyId, IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CategoriesAsync(companyId, ct).ConfigureAwait(false))), "catalog");
        Tag(app.MapPost("/api/hrm/privacy/preview", async (PrivacyPreviewInput body, IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))), "record_action");
        Tag(app.MapPost("/api/hrm/privacy-requests", async (PrivacyRequestInput body, IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create");
        Tag(app.MapPost("/api/hrm/privacy-requests/{id:guid}/complete", async (Guid id, IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CompleteAsync(id, ct).ConfigureAwait(false))), "record_action");
        Tag(app.MapPost("/api/hrm/me/data-export", async (OwnDataExportInput body, IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateOwnAsync(body, ct).ConfigureAwait(false))), "create", PrivacyPermissions.RequestOwn);
        Tag(app.MapGet("/api/hrm/me/data-export", async (IPrivacyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OwnRequestsAsync(ct).ConfigureAwait(false))), "catalog", PrivacyPermissions.RequestOwn); // S1.89b
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission = PrivacyPermissions.Manage) =>
        endpoint.WithTags("hrm.privacy").WithMetadata(new HrmEndpointMetadata(kind, "hrm.privacy_requests", permission), Core);
}
