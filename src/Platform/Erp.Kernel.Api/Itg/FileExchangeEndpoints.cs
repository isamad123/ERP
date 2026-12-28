using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>
/// The file exchange API (slice S1.74d, FR-KRN-INT-06), under <c>/api/itg/file-exchanges</c>. All of it needs <see cref="FileExchangePermissions.Manage"/> for all companies; the customer comes from the
/// host. Screen: <c>/admin/file-exchanges</c> (FR-ADM-INT-05). Error titles are localization keys.
/// </summary>
public static class FileExchangeEndpoints
{
    private const string Resource = FileExchangeCodes.Table;

    public static IEndpointRouteBuilder MapFileExchangeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/file-exchanges").WithTags(Resource);
        Tag(g.MapGet("/", (IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/", (FileExchangeRequest body, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Json(await s.CreateAsync(body, ct).ConfigureAwait(false), statusCode: StatusCodes.Status201Created))), "create");
        Tag(g.MapGet("/{id:guid}", (Guid id, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPut("/{id:guid}", (Guid id, FileExchangeRequest body, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ChangeAsync(id, body, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPost("/{id:guid}/pause", (Guid id, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.PauseAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPost("/{id:guid}/resume", (Guid id, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ResumeAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapPost("/{id:guid}/run", (Guid id, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Json(await s.RunNowAsync(id, ct).ConfigureAwait(false), statusCode: StatusCodes.Status202Accepted))), "record_action");
        Tag(g.MapGet("/{id:guid}/runs", (Guid id, [FromQuery] int? limit, IFileExchangeService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.RunsAsync(id, limit ?? 50, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}/runs/{runId:guid}/file", (Guid id, Guid runId, IFileExchangeService s, CancellationToken ct) => RunAsync(async () =>
        {
            var file = await s.ArchivedFileAsync(id, runId, ct).ConfigureAwait(false);
            return Results.File(file.Content, "application/octet-stream", file.FileName);
        })).WithMetadata(new DeviceGateMetadata(MobileCodes.PayFunction)), "record_action"); // R-2626: the service asks a phone what the file holds
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (FileExchangeException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind) => endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, FileExchangePermissions.Manage));
}
