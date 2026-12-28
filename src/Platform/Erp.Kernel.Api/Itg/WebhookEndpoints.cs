using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>
/// The webhook manager API (slice S1.74b, FR-KRN-INT-02, R-1519), under <c>/api/itg/webhooks</c>: the events that may be sent, endpoints (create shows the signing secret
/// once, rotate shows the new one once), switching on and off, a test delivery, the deliveries and attempts of an endpoint and the replay of a dead delivery. All of it
/// needs <see cref="WebhookPermissions.Manage"/>. The customer comes from the host. Error titles are localization keys (<c>webhooks.*.json</c>).
/// </summary>
public static class WebhookEndpoints
{
    private const string Resource = "itg.webhook_endpoints";

    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/webhooks").WithTags(Resource);

        Tag(g.MapGet("/event-options", (IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.EventOptionsAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapGet("/", (IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)))), "catalog");
        Wide(g.MapPost("/", (WebhookCreateRequest body, HttpContext http, IWebhookService s, CancellationToken ct) => RunAsync(async () =>
        {
            var secret = await s.CreateAsync(body, ct).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(secret, statusCode: StatusCodes.Status201Created);
        })), "create");
        Wide(g.MapPatch("/{id:guid}", (Guid id, WebhookChangeRequest body, IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ChangeAsync(id, body, ct).ConfigureAwait(false)))), "record_action");
        Wide(g.MapPost("/{id:guid}/rotate-secret", (Guid id, HttpContext http, IWebhookService s, CancellationToken ct) => RunAsync(async () =>
        {
            var secret = await s.RotateSecretAsync(id, ct).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(secret);
        })), "record_action");
        Wide(g.MapPost("/{id:guid}/enable", (Guid id, IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.EnableAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Wide(g.MapPost("/{id:guid}/disable", (Guid id, IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.DisableAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Wide(g.MapPost("/{id:guid}/test", (Guid id, IWebhookService s, CancellationToken ct) => RunAsync(async () => Results.Accepted(null, await s.TestAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}/deliveries", (Guid id, [FromQuery] string? status, [FromQuery] int? limit, IWebhookService s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.DeliveriesAsync(id, status, limit ?? 50, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/deliveries/{deliveryId:guid}/attempts", (Guid deliveryId, IWebhookService s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.AttemptsAsync(deliveryId, ct).ConfigureAwait(false)))), "record_action");
        Wide(g.MapPost("/deliveries/{deliveryId:guid}/replay", (Guid deliveryId, IWebhookService s, CancellationToken ct) =>
            RunAsync(async () => Results.Accepted(null, await s.ReplayAsync(deliveryId, ct).ConfigureAwait(false)))), "record_action");
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (WebhookException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, WebhookPermissions.Manage), kind);

    private static void Tag(RouteHandlerBuilder endpoint, string kind) => endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, WebhookPermissions.Manage));
}
