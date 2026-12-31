using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Texts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Texts;

/// <summary>
/// Per-customer text overrides (slice S1.19c, CR-127; contract "Text overrides API"): the administrator's list, change, reset, counts, export and
/// import under <c>/api/cfg/texts</c>, and the overrides the web shell loads for a language, <c>GET /api/kernel/texts</c> (any signed-in
/// person, also when the licence is locked, like labels). The generated writes of <c>cfg.text_overrides</c> are closed. Error titles are
/// localization keys (<c>Texts/Localization/texts.*.json</c>); a placeholder refusal names the key and the differences.
/// </summary>
public static class TextEndpoints
{
    public static IEndpointRouteBuilder MapTextEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string table = "cfg.text_overrides";
        var g = app.MapGroup("/api/cfg/texts").WithTags(table);
        Tag(g.MapGet("/", ([FromQuery] string? catalogue, [FromQuery] string? search, [FromQuery] bool? overriddenOnly, [FromQuery] int? offset, [FromQuery] int? limit, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, TextPermissions.Read, async () => Results.Ok(await s.ListAsync(catalogue, search, overriddenOnly == true, offset ?? 0, limit ?? 50, ct).ConfigureAwait(false)), ct)),
            "catalog", table, TextPermissions.Read);
        Tag(g.MapGet("/counts", (ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, TextPermissions.Read, async () => Results.Ok(new { items = await s.CountsAsync(ct).ConfigureAwait(false) }), ct)),
            "catalog", table, TextPermissions.Read);
        Tag(g.MapGet("/export", ([FromQuery] string? format, [FromQuery] bool? overriddenOnly, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, TextPermissions.Read, async () =>
            {
                var sheet = await s.ExportAsync(format ?? "xlsx", overriddenOnly == true, ct).ConfigureAwait(false);
                return Results.File(sheet.Content, sheet.ContentType, sheet.FileName);
            }, ct)),
            "catalog", table, TextPermissions.Read);
        Wide(g.MapPut("/", (TextOverrideWrite body, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, TextPermissions.Update, async () => Answer(await s.SetAsync(body, ct).ConfigureAwait(false)), ct)),
            "create", table, TextPermissions.Update);
        Wide(g.MapPost("/reset", (TextResetBody body, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, TextPermissions.Update, async () => Answer(await s.ResetAsync(body.Catalogue, body.Key, body.Reason, ct).ConfigureAwait(false)), ct)),
            "create", table, TextPermissions.Update);
        Wide(g.MapPost("/import", async ([FromForm] IFormFile file, [FromQuery] bool? dryRun, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            await RunAsync(p, TextPermissions.Update, async () =>
            {
                using var buffer = new MemoryStream();
                await file.CopyToAsync(buffer, ct).ConfigureAwait(false);
                var result = await s.ImportAsync(buffer.ToArray(), file.FileName, dryRun == true, ct).ConfigureAwait(false);
                return result.Held ? Results.Accepted(null, result) : Results.Ok(result);
            }, ct).ConfigureAwait(false)).DisableAntiforgery(),
            "create", table, TextPermissions.Update);

        // The overrides of a language for the web shell: every signed-in person (the shell loads them after the lazy catalogue).
        app.MapGet("/api/kernel/texts", async ([FromQuery] string? language, ITextOverrides s, IPermissionChecker p, CancellationToken ct) =>
            await Identity.SessionContextEndpoints.StartsAsync(p, ct).ConfigureAwait(false)
                ? await RefusedAsync(async () => Results.Ok(await s.ServedAsync(language ?? "en", ct).ConfigureAwait(false))).ConfigureAwait(false)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.texts")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: true), new AllowedWhenLockedMetadata()).OpenToLeavers();
        return app;
    }

    private static IResult Answer(TextOverrideResult result) =>
        result.RequestId is { } request ? Results.Accepted(null, new { status = "pending", requestId = request }) : Results.Ok(result);

    private static async Task<IResult> RunAsync(IPermissionChecker permissions, string permission, Func<Task<IResult>> action, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
        }

        return await RefusedAsync(action).ConfigureAwait(false);
    }

    /// <summary>Runs an action whose right was asked before; a refusal of the texts is an answer, never a fault of the server.</summary>
    private static async Task<IResult> RefusedAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (TextRefusedException refusal)
        {
            var extensions = new Dictionary<string, object?> { ["key"] = refusal.TextKey, ["differences"] = refusal.Differences };
            return refusal.Field is { } field
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [refusal.ErrorKey] }, statusCode: refusal.Status, title: refusal.ErrorKey, extensions: extensions)
                : Results.Problem(statusCode: refusal.Status, title: refusal.ErrorKey, extensions: extensions);
        }
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string resource, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, resource, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));
}

/// <summary>Body of a reset: the key returns to the product's wording in both languages.</summary>
public sealed record TextResetBody(string Catalogue, string Key, string? Reason);
