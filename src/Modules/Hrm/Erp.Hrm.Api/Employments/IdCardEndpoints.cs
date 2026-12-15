using System.Security.Claims;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Employments;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Employments;

/// <summary>
/// The ID card endpoints (slice S1.73a instalment 2; FR-HRM-EMP-14, R-957): issue, replace, end and the card's PDF for people with the card permissions, and the anonymous check
/// the QR code of a card opens. Reads of the rows stay the generated <c>/api/hrm/id-cards</c>. The check is on the customer's own host (the customer comes from the host name only),
/// takes no tenant, company or user id, only a card's random reference, runs as the system whatever token the caller sends, is closed until its call limits are set, and is never
/// cached; it is on the isolation suite's reviewed public list.
/// </summary>
public static class IdCardEndpoints
{
    public const string PublicPrefix = "/api/public/id-cards";
    private const string Resource = "hrm.id_cards";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmIdCardEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Tag(app.MapPost("/api/hrm/employments/{id:guid}/id-cards", async (Guid id, IdCardIssueRequest body, IIdCardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IssueAsync(id, body, ct).ConfigureAwait(false))), EmploymentPermissions.IdCardsCreate);
        Tag(app.MapPost("/api/hrm/id-cards/{id:guid}/replace", async (Guid id, IdCardReplaceRequest body, IIdCardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReplaceAsync(id, body, ct).ConfigureAwait(false))), EmploymentPermissions.IdCardsCreate);
        Tag(app.MapPost("/api/hrm/id-cards/{id:guid}/end", async (Guid id, IdCardEndRequest body, IIdCardService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndAsync(id, body, ct).ConfigureAwait(false))), EmploymentPermissions.IdCardsUpdate);
        Tag(app.MapGet("/api/hrm/id-cards/{id:guid}/file", async (Guid id, IIdCardService s, CancellationToken ct) =>
        {
            var result = await s.FileAsync(id, ct).ConfigureAwait(false);
            return result is { Outcome: PeopleOutcome.Done, Body: ExportedFile file } ? Results.File(file.Content, file.ContentType, file.FileName) : PersonEndpoints.Answer(result);
        }), EmploymentPermissions.IdCardsRead);
        return app;
    }

    /// <summary>The anonymous check of a card; mapped before the authorized group, like the careers page.</summary>
    public static IEndpointRouteBuilder MapHrmIdCardPublicEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet(PublicPrefix + "/{reference}", async (HttpContext http, string reference, IIdCardVerifier verifier, CancellationToken ct) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity());
            http.Items[PublicRequestActor.ItemKey] = PublicRequestActor.SystemUserId;
            http.Response.Headers.CacheControl = "no-store";
            var result = await verifier.VerifyAsync(http.Connection.RemoteIpAddress?.ToString(), reference, ct).ConfigureAwait(false);
            if (result.RetryAfter is { } wait)
            {
                http.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { status = "too_many" }, statusCode: result.Status);
            }

            return Results.Json(new { status = result.Answer }, statusCode: result.Status);
        }).AllowAnonymous().WithTags("id-cards").WithMetadata(new HrmEndpointMetadata("public", Resource, "-"), Core);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string permission) =>
        endpoint.WithTags(Resource).WithMetadata(new HrmEndpointMetadata("record_action", Resource, permission), Core);
}
