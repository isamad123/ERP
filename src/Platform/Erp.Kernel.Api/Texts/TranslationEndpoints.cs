using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Texts;
using Erp.Kernel.Contracts.Texts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Texts;

/// <summary>Translation of master data names (S1.74c, FR-KRN-LOC-05; contract "Translations API"): missing counts, rows, one change, and the sheet out and back.</summary>
public static class TranslationEndpoints
{
    private const string Resource = "cfg.translations";

    public static IEndpointRouteBuilder MapTranslationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/cfg/translations").WithTags(Resource);
        Tag(g.MapGet("/tables", async (ITranslationService s, CancellationToken ct) =>
            await s.TablesAsync(ct).ConfigureAwait(false) is { } tables ? Results.Ok(tables) : Forbidden()), "query", TranslationPermissions.Read);
        Tag(g.MapGet("/rows", async ([FromQuery] string table, [FromQuery] string? missing, [FromQuery] int? offset, [FromQuery] int? limit, ITranslationService s, CancellationToken ct) =>
        {
            var (result, page) = await s.RowsAsync(table, missing, offset ?? 0, limit ?? 50, ct).ConfigureAwait(false);
            return result.Outcome == AccessOutcome.Done ? Results.Ok(page) : Problem(result);
        }), "query", TranslationPermissions.Read);
        Tag(g.MapPut("/rows/{id:guid}", async (Guid id, [FromQuery] string table, TranslationChange body, ITranslationService s, CancellationToken ct) =>
        {
            var result = await s.SetAsync(table, id, body, ct).ConfigureAwait(false);
            return result.Outcome == AccessOutcome.Done ? Results.Ok(new { id }) : Problem(result);
        }), "record_action", TranslationPermissions.Update);
        Tag(g.MapGet("/export", async ([FromQuery] string? table, [FromQuery] string? format, ITranslationService s, CancellationToken ct) =>
        {
            var (result, sheet) = await s.ExportAsync(table, format ?? "xlsx", ct).ConfigureAwait(false);
            return result.Outcome == AccessOutcome.Done ? Results.File(sheet!.Content, sheet.ContentType, sheet.FileName) : Problem(result);
        }), "query", TranslationPermissions.Read);
        Tag(g.MapPost("/import", async (IFormFile file, [FromQuery] bool? dryRun, ITranslationService s, CancellationToken ct) =>
        {
            using var stream = new MemoryStream();
            await file.CopyToAsync(stream, ct).ConfigureAwait(false);
            var outcome = await s.ImportAsync(stream.ToArray(), file.FileName, dryRun ?? false, ct).ConfigureAwait(false);
            return outcome.Result.Outcome == AccessOutcome.Done ? Results.Ok(new { changed = outcome.Changed })
                : outcome.Result.Outcome != AccessOutcome.Invalid ? Problem(outcome.Result)
                : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: outcome.Result.Error, extensions: new Dictionary<string, object?> { ["problems"] = outcome.Problems });
        }).DisableAntiforgery(), "create", TranslationPermissions.Update);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) => endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, permission));

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");

    private static IResult Problem(AccessResult result) => result.Outcome switch
    {
        AccessOutcome.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found"),
        AccessOutcome.Forbidden => Forbidden(),
        AccessOutcome.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error),
        _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error),
    };
}
