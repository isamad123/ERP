using System.Globalization;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Audit;

/// <summary>Body of <c>POST /api/aud/verify</c>: the first and last day (UTC) to check.</summary>
public sealed record VerifyRequest(DateOnly? From, DateOnly? To);

/// <summary>
/// Audit endpoints (slice S1.07 build item 6; FR-KRN-AUD-02/03/04/07, ADM-USR-04): change-log search, one record's history,
/// access log, security events, the user's own sign-ins, CSV export (logged) and the chain check. Every value passes
/// through the viewer's field security. Error titles are localization keys (<c>Audit/Localization/audit.*.json</c>).
/// </summary>
public static class AuditEndpoints
{
    private static readonly string[] Actions = ["create", "update", "delete", "status"];
    private static readonly string[] Sources = ["ui", "api", "import", "job", "system", "ai"];
    private static readonly string[] SeverityValues = ["info", "warning", "critical"];

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var aud = app.MapGroup("/api/aud").WithTags("aud");

        Tag(aud.MapGet("/changes", (
                [FromQuery] Guid? userId, [FromQuery] string? entityType, [FromQuery] Guid? entityId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
                [FromQuery] string? action, [FromQuery] string? source, [FromQuery] string? cursor, [FromQuery] int? limit,
                IAuditQueryService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, AuditPermissions.ViewChanges, async () =>
                ValidChange(action, source) is { } bad ? bad
                    : Results.Ok(await s.ChangesAsync(new ChangeQuery(userId, entityType, entityId, from, to, action, source, cursor, limit ?? AuditLimits.DefaultPage), ct).ConfigureAwait(false)), ct))
            .WithMetadata(new DeviceGateMetadata(PayFunction)).AddEndpointFilter((context, next) => ChangesOfPayAsync(context, next, AuditPermissions.ViewChanges)),
            "query", "aud.change_log", AuditPermissions.ViewChanges);

        Tag(aud.MapGet("/history/{entityType}/{id:guid}", (string entityType, Guid id, IAuditQueryService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, AuditPermissions.ViewHistory, async () =>
                await s.HistoryAsync(entityType, id, ct).ConfigureAwait(false) is { } items ? Results.Ok(items) : NotFound(), ct))
            .WithMetadata(new DeviceGateMetadata(PayFunction)).AddEndpointFilter(HistoryOfPayAsync),
            "record", "aud.change_log", AuditPermissions.ViewHistory);

        Wide(aud.MapGet("/access-log", (
                [FromQuery] Guid? userId, [FromQuery] string? entityType, [FromQuery] Guid? entityId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
                [FromQuery] string? cursor, [FromQuery] int? limit, IAuditQueryService s, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.ViewAccessLog, async () =>
                Results.Ok(await s.AccessLogAsync(new AccessLogQuery(userId, entityType, entityId, from, to, cursor, limit ?? AuditLimits.DefaultPage), ct).ConfigureAwait(false)), ct)),
            "query", "aud.access_log", AuditPermissions.ViewAccessLog);

        Wide(aud.MapGet("/security-events", (
                [FromQuery] string? eventType, [FromQuery] string? severity, [FromQuery] string? actor, [FromQuery] string? subject,
                [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? cursor, [FromQuery] int? limit,
                IAuditQueryService s, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.ViewSecurityEvents, async () =>
                severity is not null && !SeverityValues.Contains(severity) ? Invalid("errors.audit.filter_invalid")
                    : Results.Ok(await s.SecurityEventsAsync(new SecurityEventQuery(eventType, severity, actor, subject, from, to, cursor, limit ?? AuditLimits.DefaultPage), ct).ConfigureAwait(false)), ct)),
            "query", "aud.security_events", AuditPermissions.ViewSecurityEvents);

        // G7 (B77, R-3766; FR-XM-32): one report of every decision where a rule was overridden.
        Wide(aud.MapGet("/exceptions", ([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? cursor, [FromQuery] int? limit, IExceptionReport s, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.ViewSecurityEvents, async () =>
                Results.Ok(await s.ReadAsync(from, to, cursor, limit ?? AuditLimits.DefaultPage, ct).ConfigureAwait(false)), ct)),
            "query", "aud.security_events", AuditPermissions.ViewSecurityEvents);

        Tag(aud.MapGet("/my-sign-ins", ([FromQuery] string? cursor, [FromQuery] int? limit, IAuditQueryService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, "iam.self.manage", async () =>
                Results.Ok(await s.MySignInsAsync(cursor, limit ?? AuditLimits.DefaultPage, ct).ConfigureAwait(false)), ct)),
            "self", "aud.security_events", "iam.self.manage");

        Tag(aud.MapGet("/export", (
                [FromQuery] Guid? userId, [FromQuery] string? entityType, [FromQuery] Guid? entityId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
                [FromQuery] string? action, [FromQuery] string? source, IAuditQueryService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            RunAsync(p, AuditPermissions.Export, async () =>
            {
                if (ValidChange(action, source) is { } bad)
                {
                    return bad;
                }

                var export = await s.ExportChangesAsync(new ChangeQuery(userId, entityType, entityId, from, to, action, source, null, AuditLimits.ExportRows), ct).ConfigureAwait(false);
                http.Response.Headers["X-Export-Rows"] = export.Rows.ToString(CultureInfo.InvariantCulture);
                http.Response.Headers["X-Export-Truncated"] = export.Truncated ? "true" : "false";
                return Results.File(Encoding.UTF8.GetBytes(export.Csv), "text/csv; charset=utf-8", "change-log.csv");
            }, ct)).WithMetadata(new AllowedWhenLockedMetadata(), new DeviceGateMetadata(PayFunction)).AddEndpointFilter((context, next) => ChangesOfPayAsync(context, next, AuditPermissions.Export)), // the export the specification allows when locked (slice S1.09 ruling Q5)
            "query", "aud.change_log", AuditPermissions.Export);

        Wide(aud.MapPost("/verify", (VerifyRequest body, IAuditVerifier v, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.Verify, async () =>
                body.From is null || body.To is null ? Invalid("errors.audit.range_invalid")
                    : Results.Ok(await v.VerifyAsync(body.From.Value, body.To.Value, ct).ConfigureAwait(false)), ct)),
            "verify", "aud.change_log", AuditPermissions.Verify);

        // S1.74a (FR-KRN-AUD-05, R-1268): the archived months and a repeatable verification of one archive file.
        Wide(aud.MapGet("/archives", (IAuditArchives a, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.Verify, async () => Results.Ok(await a.ListAsync(ct).ConfigureAwait(false)), ct)),
            "query", "aud.archives", AuditPermissions.Verify);
        Wide(aud.MapPost("/archives/{id:guid}/verify", (Guid id, IAuditArchives a, ICallerAccess p, CancellationToken ct) =>
            RunForAllCompaniesAsync(p, AuditPermissions.Verify, async () =>
            {
                try
                {
                    return Results.Ok(await a.VerifyAsync(id, ct).ConfigureAwait(false));
                }
                catch (AuditArchiveException ex)
                {
                    return Results.Problem(statusCode: ex.Status, title: ex.Message);
                }
            }, ct)),
            "verify", "aud.archives", AuditPermissions.Verify);
        return app;
    }

    private static IResult? ValidChange(string? action, string? source) =>
        (action is not null && !Actions.Contains(action)) || (source is not null && !Sources.Contains(source)) ? Invalid("errors.audit.filter_invalid") : null;

    private static async Task<IResult> RunAsync(IPermissionChecker permissions, string permission, Func<Task<IResult>> action, CancellationToken cancellationToken) =>
        await AnswerAsync(await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false), action).ConfigureAwait(false);

    /// <summary>What belongs to the whole customer (the access log, the security events, the seals of the history and its archives): the right is asked for all companies (S1.98).</summary>
    private static async Task<IResult> RunForAllCompaniesAsync(ICallerAccess caller, string permission, Func<Task<IResult>> action, CancellationToken cancellationToken) =>
        await AnswerAsync(await caller.CoversCompanyAsync(permission, null, cancellationToken).ConfigureAwait(false), action).ConfigureAwait(false);

    private static async Task<IResult> AnswerAsync(bool allowed, Func<Task<IResult>> action)
    {
        if (!allowed)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
        }

        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ArgumentException ex) when (ex.Message.StartsWith("errors.audit.", StringComparison.Ordinal))
        {
            return Invalid(ex.Message);
        }
        catch (AccessDeniedException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.ErrorCode);
        }
    }

    /// <summary>The phone gate's function of a person's pay (the default of <c>iam.device.trusted_functions</c> and <c>iam.step_up.actions</c>).</summary>
    private const string PayFunction = MobileCodes.PayFunction;

    /// <summary>
    /// S1.76b (FR-HRM-MSEC-09, R-2318): the history of a record whose table has a salary-class field shows the amounts themselves, so a phone is asked for it exactly as for the record; the
    /// history of every other record answers without the gate, and a browser is never asked.
    /// </summary>
    private static async ValueTask<object?> HistoryOfPayAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var permissions = http.RequestServices.GetRequiredService<IPermissionChecker>();
        // Who may not read the history or the record at all goes on to the ordinary refusal (HistoryAsync asks the same two permissions).
        if (http.Request.RouteValues["entityType"]?.ToString() is { } type
            && await permissions.HasPermissionAsync(AuditPermissions.ViewHistory, http.RequestAborted).ConfigureAwait(false)
            && await permissions.HasPermissionAsync(type + ".read", http.RequestAborted).ConfigureAwait(false)
            && HoldsPay(http, type) && await PayGate.RefusalAsync(http).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return await next(context).ConfigureAwait(false);
    }

    /// <summary>The search of the change log and its quick export (R-2626): asked when it may find a record with pay, so when it names such a table or none at all.</summary>
    private static async ValueTask<object?> ChangesOfPayAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next, string permission)
    {
        var http = context.HttpContext;
        var type = http.Request.Query["entityType"].ToString();
        if (await http.RequestServices.GetRequiredService<IPermissionChecker>().HasPermissionAsync(permission, http.RequestAborted).ConfigureAwait(false)
            && (type.Length == 0 || HoldsPay(http, type)) && await PayGate.RefusalAsync(http).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return await next(context).ConfigureAwait(false);
    }

    private static bool HoldsPay(HttpContext http, string type) =>
        http.RequestServices.GetRequiredService<ResourceCatalog>().Find(type) is { HoldsPay: true };

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AuditEndpointMetadata(kind, resource, permission));

    /// <summary>An endpoint about the whole customer (<see cref="RunForAllCompaniesAsync"/>): the mark lets the session leave the right out for whoever holds it for some companies only (S1.94, R-2861).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        Tag(endpoint.WithMetadata(new CustomerWideMetadata(permission)), kind, resource, permission);

    private static IResult Invalid(string error) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: error);

    private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.audit.not_found");
}
