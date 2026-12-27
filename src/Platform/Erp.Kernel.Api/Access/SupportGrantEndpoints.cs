using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Access;

/// <summary>A decision's note (optional, at most 500 characters).</summary>
public sealed record SupportDecisionBody(string? Note);

/// <summary>
/// The customer's support-access page (slice S1.63b, Build item 10; FR-ADM-SEC-09): <c>GET /api/iam/support-grants</c> with <c>iam.support_grants.read</c>;
/// approve, reject and revoke with <c>iam.support_grants.decide</c>. A support grant itself never reaches <c>/api/iam</c> (the gate), so the vendor can never
/// decide their own request here.
/// </summary>
public static class SupportGrantEndpoints
{
    /// <summary>The customer's copy of the grants (the table the isolation suite probes).</summary>
    public const string Resource = "iam.support_grant_mirrors";

    public static IEndpointRouteBuilder MapSupportGrantEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/api/iam/support-grants", async (ISupportGrants grants, IPermissionChecker permissions, CancellationToken ct) =>
                await permissions.HasPermissionAsync(SupportGrantPermissions.Read, ct).ConfigureAwait(false)
                    ? Results.Ok(new { items = await grants.ListAsync(ct).ConfigureAwait(false) })
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("iam.support_grants").WithMetadata(new AccessEndpointMetadata("catalog", Resource, SupportGrantPermissions.Read), new AllowedWhenLockedMetadata());
        Decide(app, "approve", (g, id, note, ct) => g.ApproveAsync(id, note, ct));
        Decide(app, "reject", (g, id, note, ct) => g.RejectAsync(id, note, ct));
        Decide(app, "revoke", (g, id, note, ct) => g.RevokeAsync(id, note, ct));
        return app;
    }

    private static void Decide(IEndpointRouteBuilder app, string action, Func<ISupportGrants, Guid, string?, CancellationToken, Task<SupportGrantResult>> run)
    {
        var endpoint = app.MapPost($"/api/iam/support-grants/{{id:guid}}/{action}", async (Guid id, SupportDecisionBody? body, ISupportGrants grants, CancellationToken ct) =>
            {
                var result = await run(grants, id, body?.Note, ct).ConfigureAwait(false);
                return result.Done ? Results.Ok(result.Grant)
                    : result.NotFound ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found")
                    : result.Error == "errors.access.forbidden" ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: result.Error)
                    : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error);
            })
            .WithTags("iam.support_grants")
            .WithMetadata(new AccessEndpointMetadata("record_action", Resource, SupportGrantPermissions.Decide), new AllowedWhenLockedMetadata())
            // A revoke works whatever the licence state: the customer can always end the vendor's access.
            .WithMetadata(action == "revoke" ? [new AllowedWhenReadOnlyMetadata()] : []);
        if (action != "revoke")
        {
            // The vendor then sees the whole customer, so letting it in is decided by a right for all companies; ending it is open to every holder (S1.94, R-2860).
            Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, SupportGrantPermissions.Decide);
        }
    }
}
