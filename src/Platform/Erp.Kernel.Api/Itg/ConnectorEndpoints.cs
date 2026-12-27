using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>
/// The connector manager API (slice S1.74d, FR-ADM-INT-03), under <c>/api/itg/connector-catalogue</c>: the connectors the product ships by group, what is configured, the health checks and their log. A connector
/// is named by its catalogue code, with <c>connectorId</c> when it is a row of its own. It changes no configuration and never shows a secret.
/// </summary>
public static class ConnectorEndpoints
{
    private const string Resource = "itg.connectors";

    public static IEndpointRouteBuilder MapConnectorEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/connector-catalogue").WithTags(Resource);
        Tag(g.MapGet("/", (IConnectorManager s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.CatalogueAsync(ct).ConfigureAwait(false)))), "catalog", ConnectorPermissions.Read);
        Tag(g.MapGet("/{code}/events", (string code, [FromQuery] Guid? connectorId, [FromQuery] int? limit, IConnectorManager s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.EventsAsync(code, connectorId, limit ?? 50, ct).ConfigureAwait(false)))), "record_action", ConnectorPermissions.Read);
        Wide(g.MapPost("/{code}/check", (string code, [FromQuery] Guid? connectorId, IConnectorManager s, CancellationToken ct) => RunAsync(async () =>
        {
            await s.RequestCheckAsync(code, connectorId, ct).ConfigureAwait(false);
            return Results.Accepted();
        })), "record_action", ConnectorPermissions.Check);
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ConnectorException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) => endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, permission));
}
