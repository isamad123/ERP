using System.IO.Compression;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Sync;

/// <summary>
/// The sync endpoints of phones (slice S1.61b Build items 7 to 11; FR-KRN-SYN-02, SYN-03, SYN-07, SYN-08, FR-KRN-NTF-08, FR-HRM-API-09): the delta sync of a module's
/// entities, the receipts of the phone's actions, chunked uploads, push tokens and the administrators' sync health. Every one is gated by the mobile entitlement key
/// (for a customer without it they answer like paths that do not exist); the phone endpoints act only for the signed-in, device-bound session (the customer comes
/// from the host, the phone from the token). These are the only new mobile endpoints: business actions are the modules' ordinary endpoints (FR-HRM-API-14).
/// </summary>
public static class SyncEndpoints
{
    /// <summary>The largest chunk body read (the largest <c>itg.upload.chunk_bytes</c>).</summary>
    private const int MaxChunk = 4 * 1024 * 1024;

    public static IEndpointRouteBuilder MapSyncEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var mobile = new EntitlementMetadata(MobileCodes.Entitlement, EntitlementMetadata.KernelModule);
        var g = app.MapGroup("/api/sync").WithTags("sync");

        Phone(g.MapGet("/entities", (ISyncService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.EntitiesAsync(ct).ConfigureAwait(false)), ct)), mobile);
        Phone(g.MapGet("/receipts", ([FromQuery(Name = "key")] string[]? keys, ISyncService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.ReceiptsAsync(keys ?? [], ct).ConfigureAwait(false)), ct)), mobile);
        Phone(g.MapGet("/{entity}", (string entity, [FromQuery] string? token, [FromQuery] int? limit, ISyncService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            RunAsync(p, async () => Compressed(http, await s.PageAsync(entity, token, limit, ct).ConfigureAwait(false)), ct)), mobile);

        Phone(g.MapPost("/uploads", (UploadOpenRequest body, IUploadService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Json((await s.OpenAsync(body, ct).ConfigureAwait(false)).Receipt, ClientActionAnswers.Json, statusCode: StatusCodes.Status201Created), ct)), mobile)
            .WithMetadata(new MobileCommandMetadata(SyncCodes.UploadOpenCommand));
        Phone(g.MapGet("/uploads/{id:guid}", (Guid id, IUploadService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)), ct)), mobile);
        Phone(g.MapPut("/uploads/{id:guid}/chunks/{index:int}", (Guid id, int index, HttpContext http, IUploadService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () =>
            {
                var content = await ReadAsync(http.Request, ct).ConfigureAwait(false);
                return content is null
                    ? Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: SyncErrors.ChunkLength)
                    : Results.Ok(await s.PutChunkAsync(id, index, http.Request.Headers["X-Chunk-Sha256"].ToString(), content, ct).ConfigureAwait(false));
            }, ct)), mobile);
        Phone(g.MapPost("/uploads/{id:guid}/complete", (Guid id, IUploadService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.CompleteAsync(id, ct).ConfigureAwait(false)), ct)).WithMetadata(new PhoneWriteLaneMetadata()), mobile);
        Phone(g.MapPost("/uploads/{id:guid}/abort", (Guid id, IUploadService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.AbortAsync(id, ct).ConfigureAwait(false)), ct)), mobile);

        var push = app.MapGroup("/api/ntf/push-tokens").WithTags("ntf.push");
        Phone(push.MapPut("/", (PushTokenRequest body, IPushTokenService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.PutAsync(body, ct).ConfigureAwait(false)), ct)), mobile);
        Phone(push.MapGet("/", (IPushTokenService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => Results.Ok(await s.MineAsync(ct).ConfigureAwait(false)), ct)), mobile);
        Phone(push.MapDelete("/{provider}", (string provider, IPushTokenService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, async () => await s.RemoveAsync(provider, ct).ConfigureAwait(false) ? Results.NoContent() : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found"), ct)), mobile);

        app.MapGet("/api/jobs/sync-health", async (ISyncHealth s, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await s.ReadAsync(ct).ConfigureAwait(false));
            }
            catch (SyncRequestException e)
            {
                return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
            }
        }).WithTags("job").WithMetadata(new SyncEndpointMetadata("catalog", SyncCodes.HealthPermission), mobile);
        return app;
    }

    private static RouteHandlerBuilder Phone(RouteHandlerBuilder endpoint, EntitlementMetadata mobile) =>
        endpoint.WithMetadata(new SyncEndpointMetadata("device", IdentityPermissions.SelfManage), mobile);

    /// <summary>A phone endpoint acts for the signed-in person's own phone: the person needs <c>iam.self.manage</c> (as every self endpoint); refusals are problem details with the key.</summary>
    private static async Task<IResult> RunAsync(IPermissionChecker permissions, Func<Task<IResult>> action, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: IdentityEndpoints.Forbidden);
        }

        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (SyncRequestException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    /// <summary>A sync page, gzip-compressed when the phone accepts it (FR-KRN-SYN-02: compressed).</summary>
    private static IResult Compressed(HttpContext http, SyncPage page)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(page, ClientActionAnswers.Json);
        http.Response.Headers.Vary = "Accept-Encoding";
        if (!http.Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Bytes(json, "application/json");
        }

        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(json);
        }

        http.Response.Headers.ContentEncoding = "gzip";
        return Results.Bytes(buffer.ToArray(), "application/json");
    }

    private static async Task<byte[]?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > MaxChunk)
            {
                return null;
            }

            await copy.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return copy.ToArray();
    }
}
