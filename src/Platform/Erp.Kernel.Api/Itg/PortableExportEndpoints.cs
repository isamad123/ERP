using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>The body of a portable export request.</summary>
public sealed record PortableExportRequestBody(string? Reason);

/// <summary>
/// The portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518), under <c>/api/itg/portable-exports</c>: ask (a second person approves), list, one and download a part.
/// All of it needs <see cref="PortableExportPermissions.Manage"/> and works in a read-only or locked licence, as an exit must. Error titles are localization keys.
/// </summary>
public static class PortableExportEndpoints
{
    private const string Resource = "itg.portable_exports";

    public static IEndpointRouteBuilder MapPortableExportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/portable-exports").WithTags(Resource);
        Tag(g.MapPost("/", (PortableExportRequestBody body, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Accepted(null, await s.RequestAsync(body.Reason, ct).ConfigureAwait(false)))), "create");
        Tag(g.MapGet("/", (IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/{id:guid}/start", (Guid id, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Accepted(null, await s.StartAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}", (Guid id, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}/parts/{part:int}", (Guid id, int part, IPortableExportService s, CancellationToken ct) => RunAsync(async () =>
        {
            var file = await s.DownloadAsync(id, part, ct).ConfigureAwait(false);
            return Results.File(file.Content, "application/zip", file.FileName);
        })), "record_action");
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (PortableExportException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, PortableExportPermissions.Manage), new AllowedWhenReadOnlyMetadata(), new AllowedWhenLockedMetadata());
}
