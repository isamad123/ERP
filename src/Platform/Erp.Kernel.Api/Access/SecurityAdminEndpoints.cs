using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Access;

/// <summary>Body of a new field class (FR-ADM-SEC-05).</summary>
public sealed record FieldClassificationBody(string? Resource, string? FieldKey, string? FieldClass, string? Reason);

/// <summary>Body of a security alert rule (FR-ADM-SEC-03).</summary>
public sealed record SecurityAlertRuleBody(
    string? Code, string? Name, string? Kind, int? Threshold, int? WindowMinutes, List<Guid>? RecipientUserIds, List<string>? RecipientRoleCodes, bool? Active, long? RowVersion);

/// <summary>
/// Security administration endpoints of slice S1.74a (CR-164) under <c>/api/iam</c>: the security alert rules (FR-ADM-SEC-03) the security dashboard (FR-ADM-SEC-01) and, under <c>/api/cfg</c>, administrators' field classes (FR-ADM-SEC-05). Every endpoint carries its
/// permission in <see cref="AccessEndpointMetadata"/> for the tenant-isolation suite.
/// </summary>
public static class SecurityAdminEndpoints
{
    public const string AlertRules = "iam.security_alert_rules";
    public const string Dashboard = "iam.users";
    public const string Classifications = "cfg.field_classifications";

    public static IEndpointRouteBuilder MapSecurityAdminEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/iam").WithTags("iam");
        Wide(g.MapGet("/security-alert-rules", async (ISecurityAlertRules s, CancellationToken ct) =>
            await s.ListAsync(ct).ConfigureAwait(false) is { } items ? Results.Ok(new { items }) : Forbidden()),
            "catalog", AlertRules, SecurityAdminPermissions.AlertsRead);
        Wide(g.MapPost("/security-alert-rules", (SecurityAlertRuleBody body, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.AddAsync(Request(body), ct), created: "/api/iam/security-alert-rules/")),
            "create", AlertRules, SecurityAdminPermissions.AlertsManage);
        Wide(g.MapPut("/security-alert-rules/{id:guid}", (Guid id, SecurityAlertRuleBody body, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.ChangeAsync(id, Request(body), ct))),
            "record_action", AlertRules, SecurityAdminPermissions.AlertsManage);
        Wide(g.MapPost("/security-alert-rules/{id:guid}/end", (Guid id, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.EndAsync(id, ct))),
            "record_action", AlertRules, SecurityAdminPermissions.AlertsManage);
        Wide(g.MapGet("/security-dashboard", async (ISecurityDashboard s, CancellationToken ct) =>
            await s.ReadAsync(ct).ConfigureAwait(false) is { } dashboard ? Results.Ok(dashboard) : Forbidden()),
            "query", Dashboard, SecurityAdminPermissions.DashboardRead);
        Tag(g.MapGet("/access-explain", async ([Microsoft.AspNetCore.Mvc.FromQuery] Guid? userId, [Microsoft.AspNetCore.Mvc.FromQuery] string? permission,
                [Microsoft.AspNetCore.Mvc.FromQuery] Guid? recordId, [Microsoft.AspNetCore.Mvc.FromQuery] string? field,
                [Microsoft.AspNetCore.Mvc.FromQuery] Guid? companyId, [Microsoft.AspNetCore.Mvc.FromQuery] string? recordNumber, IAccessExplainer s, Erp.BuildingBlocks.Application.Security.IPermissionChecker p, CancellationToken ct) =>
            !await p.HasPermissionAsync(SecurityAdminPermissions.AccessExplain, ct).ConfigureAwait(false) ? Forbidden()
                : userId is not { } user || string.IsNullOrWhiteSpace(permission) || (!string.IsNullOrWhiteSpace(recordNumber) && (companyId is null || recordId is not null)) ? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "errors.data.invalid_request")
                : await (string.IsNullOrWhiteSpace(recordNumber)
                    ? s.ExplainAsync(user, permission.Trim(), recordId, string.IsNullOrWhiteSpace(field) ? null : field.Trim(), ct)
                    : s.ExplainNumberAsync(user, permission.Trim(), companyId!.Value, recordNumber, string.IsNullOrWhiteSpace(field) ? null : field.Trim(), ct)).ConfigureAwait(false) is { } answer ? Results.Ok(answer)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found")),
            "query", Dashboard, SecurityAdminPermissions.AccessExplain);
        Tag(g.MapGet("/roles/export", async ([Microsoft.AspNetCore.Mvc.FromQuery] string? codes, IRoleExport s, CancellationToken ct) =>
            await s.ExportAsync(string.IsNullOrWhiteSpace(codes) ? null : codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), ct).ConfigureAwait(false) is { } objects
                ? Results.Ok(new { objects })
                : Forbidden()),
            "catalog", "iam.roles", "iam.roles.read");
        Tag(g.MapGet("/keys", async (IKeyStatus s, CancellationToken ct) =>
            await s.ReadAsync(ct).ConfigureAwait(false) is { } keys ? Results.Ok(keys) : Forbidden()),
            "query", Dashboard, SecurityAdminPermissions.KeysRead);
        // S1.74a2 (FR-ADM-SEC-04, R-1380): on premises, ask for a field-key rotation; a second person approves it in the approvals inbox.
        Wide(g.MapPost("/keys/field-key/rotation", (ReasonBody body, IFieldKeyRotation s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.RequestAsync(body.Reason, ct))),
            "create", Dashboard, SecurityAdminPermissions.KeysRotate);
        var cfg = app.MapGroup("/api/cfg").WithTags("cfg");
        Wide(cfg.MapGet("/field-classifications", async (IFieldClassifications s, CancellationToken ct) =>
            await s.ListAsync(ct).ConfigureAwait(false) is { } items ? Results.Ok(new { items }) : Forbidden()),
            "catalog", Classifications, SecurityAdminPermissions.ClassificationsRead);
        Wide(cfg.MapPost("/field-classifications", (FieldClassificationBody body, IFieldClassifications s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.AddAsync(new FieldClassificationRequest(body.Resource, body.FieldKey, body.FieldClass, body.Reason), ct), created: "/api/cfg/field-classifications/")),
            "create", Classifications, SecurityAdminPermissions.ClassificationsManage);
        Wide(cfg.MapPost("/field-classifications/{id:guid}/end", (Guid id, ReasonBody body, IFieldClassifications s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.EndAsync(id, body.Reason, ct))),
            "record_action", Classifications, SecurityAdminPermissions.ClassificationsManage);
        return app;
    }

    private static SecurityAlertRuleRequest Request(SecurityAlertRuleBody b) =>
        new(b.Code, b.Name, b.Kind, b.Threshold, b.WindowMinutes, b.RecipientUserIds, b.RecipientRoleCodes, b.Active, b.RowVersion);

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string resource, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, resource, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
}
