using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Access;

public sealed record SodRuleBody(
    string? SuggestionCode, string? Code, Dictionary<string, string>? Name, Dictionary<string, string>? Description, string? Severity, string? Scope, string? Left, string? Right, string? Reason);

public sealed record SodRuleChangeBody(Dictionary<string, string>? Name, Dictionary<string, string>? Description, string? Severity, string? Reason, long? RowVersion);

public sealed record SodAcknowledgeBody(Guid? RuleId, Guid? UserId, string? Note);

/// <summary>
/// Segregation-of-duties endpoints (slice S1.63c Build item 14; FR-KRN-IAM-15, FR-ADM-ROL-08) under <c>/api/iam/sod</c>, gated by the licence key
/// <see cref="SodCodes.Entitlement"/>: reads with <see cref="SodPermissions.Read"/> (suggestions, rules, findings, the conflict report), changes with
/// <see cref="SodPermissions.Manage"/> (a rule change answers 202 while it waits for a second person). Rules already in force are enforced whatever the licence.
/// </summary>
public static class SodEndpoints
{
    public const string Rules = "iam.sod_rules";
    public const string Findings = "iam.sod_findings";

    public static IEndpointRouteBuilder MapSodEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var licence = new EntitlementMetadata(SodCodes.Entitlement, EntitlementMetadata.KernelModule);
        var g = app.MapGroup("/api/iam/sod").WithTags(Rules);
        Tag(g.MapGet("/suggestions", async (ISodService s, Erp.BuildingBlocks.Application.Security.IPermissionChecker p, CancellationToken ct) =>
            await p.HasPermissionAsync(SodPermissions.Read, ct).ConfigureAwait(false) ? Results.Ok(new { items = await s.SuggestionsAsync(ct).ConfigureAwait(false) }) : Forbidden()),
            "catalog", Rules, SodPermissions.Read, licence);
        Tag(g.MapGet("/rules", async ([FromQuery] bool? history, ISodService s, CancellationToken ct) =>
            await s.RulesAsync(history == true, ct).ConfigureAwait(false) is { } rules ? Results.Ok(new { items = rules }) : Forbidden()),
            "catalog", Rules, SodPermissions.Read, licence);
        Tag(g.MapPost("/rules", (SodRuleBody body, ISodService s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.AddRuleAsync(new SodRuleRequest(body.SuggestionCode, body.Code, body.Name, body.Description, body.Severity, body.Scope, body.Left, body.Right, body.Reason), ct),
                created: "/api/iam/sod/rules/")), "create", Rules, SodPermissions.Manage, licence);
        Tag(g.MapPut("/rules/{id:guid}", (Guid id, SodRuleChangeBody body, ISodService s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.ChangeRuleAsync(id, new SodRuleChangeRequest(body.Name, body.Description, body.Severity, body.Reason, body.RowVersion), ct))),
            "record_action", Rules, SodPermissions.Manage, licence);
        Tag(g.MapPost("/rules/{id:guid}/end", (Guid id, ReasonBody body, ISodService s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.EndRuleAsync(id, body.Reason, ct))), "record_action", Rules, SodPermissions.Manage, licence);
        Tag(g.MapGet("/findings", async ([FromQuery] Guid? userId, [FromQuery] Guid? before, [FromQuery] int? limit, ISodService s, CancellationToken ct) =>
            await s.FindingsAsync(userId, before, limit ?? 100, ct).ConfigureAwait(false) is { } items ? Results.Ok(new { items }) : Forbidden()),
            "query", Findings, SodPermissions.Read, licence);
        Tag(g.MapGet("/conflicts", async (ISodService s, CancellationToken ct) =>
            await s.ConflictsAsync(ct).ConfigureAwait(false) is { } items ? Results.Ok(new { items }) : Forbidden()),
            "catalog", Rules, SodPermissions.Read, licence);
        Tag(g.MapPost("/conflicts/acknowledge", (SodAcknowledgeBody body, ISodService s, CancellationToken ct) =>
            body.RuleId is not { } rule || body.UserId is not { } user
                ? Task.FromResult(Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "errors.data.invalid_request"))
                : AccessEndpoints.Answer(s.AcknowledgeAsync(rule, user, body.Note, ct))), "create", Findings, SodPermissions.Manage, licence);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission, EntitlementMetadata licence) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission), licence);

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
}
