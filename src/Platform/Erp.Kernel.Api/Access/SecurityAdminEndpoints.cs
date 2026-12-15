using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Access;

/// <summary>Body of a security alert rule (FR-ADM-SEC-03).</summary>
public sealed record SecurityAlertRuleBody(
    string? Code, string? Name, string? Kind, int? Threshold, int? WindowMinutes, List<Guid>? RecipientUserIds, List<string>? RecipientRoleCodes, bool? Active, long? RowVersion);

/// <summary>
/// Security administration endpoints of slice S1.74a (CR-164) under <c>/api/iam</c>: the security alert rules (FR-ADM-SEC-03). Every endpoint carries its
/// permission in <see cref="AccessEndpointMetadata"/> for the tenant-isolation suite.
/// </summary>
public static class SecurityAdminEndpoints
{
    public const string AlertRules = "iam.security_alert_rules";

    public static IEndpointRouteBuilder MapSecurityAdminEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/iam").WithTags("iam");
        Tag(g.MapGet("/security-alert-rules", async (ISecurityAlertRules s, CancellationToken ct) =>
            await s.ListAsync(ct).ConfigureAwait(false) is { } items ? Results.Ok(new { items }) : Forbidden()),
            "catalog", AlertRules, SecurityAdminPermissions.AlertsRead);
        Tag(g.MapPost("/security-alert-rules", (SecurityAlertRuleBody body, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.AddAsync(Request(body), ct), created: "/api/iam/security-alert-rules/")),
            "create", AlertRules, SecurityAdminPermissions.AlertsManage);
        Tag(g.MapPut("/security-alert-rules/{id:guid}", (Guid id, SecurityAlertRuleBody body, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.ChangeAsync(id, Request(body), ct))),
            "record_action", AlertRules, SecurityAdminPermissions.AlertsManage);
        Tag(g.MapPost("/security-alert-rules/{id:guid}/end", (Guid id, ISecurityAlertRules s, CancellationToken ct) =>
            AccessEndpoints.Answer(s.EndAsync(id, ct))),
            "record_action", AlertRules, SecurityAdminPermissions.AlertsManage);
        return app;
    }

    private static SecurityAlertRuleRequest Request(SecurityAlertRuleBody b) =>
        new(b.Code, b.Name, b.Kind, b.Threshold, b.WindowMinutes, b.RecipientUserIds, b.RecipientRoleCodes, b.Active, b.RowVersion);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
}
