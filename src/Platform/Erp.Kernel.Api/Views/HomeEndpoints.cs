using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Views;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Views;

/// <summary>
/// The home page set-up per role (slice S1.91; contract "Home set-up API"): the administrator reads and changes it under <c>/api/cfg/home-setup</c>;
/// <c>GET /api/kernel/home</c> answers the signed-in person's own.
/// </summary>
public static class HomeEndpoints
{
    public static IEndpointRouteBuilder MapHomeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        const string table = "cfg.home_layouts";
        var g = app.MapGroup("/api/cfg/home-setup").WithTags(table);
        Tag(g.MapGet("/", (IHomeLayoutService s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, HomeLayoutPermissions.Read, async () => Results.Ok(await s.SetupAsync(ct).ConfigureAwait(false)), ct)),
            "catalog", table, HomeLayoutPermissions.Read);
        Tag(g.MapPut("/order", (HomeOrderWrite body, IHomeLayoutService s, ICallerAccess caller, IPermissionChecker p, CancellationToken ct) =>
            ChangeAsync(caller, p, async () => Answer(await s.ReorderAsync(body, ct).ConfigureAwait(false)), ct)),
            "create", table, HomeLayoutPermissions.Update);
        Tag(g.MapPut("/{id:guid}", (Guid id, HomeLayoutWrite body, IHomeLayoutService s, ICallerAccess caller, IPermissionChecker p, CancellationToken ct) =>
            ChangeAsync(caller, p, async () => Answer(await s.SaveAsync(id, body, ct).ConfigureAwait(false)), ct)),
            "record_action", table, HomeLayoutPermissions.Update);
        Tag(g.MapDelete("/{id:guid}", (Guid id, [FromQuery] long? rowVersion, IHomeLayoutService s, ICallerAccess caller, IPermissionChecker p, CancellationToken ct) =>
            ChangeAsync(caller, p, async () => rowVersion is { } version
                ? Answer(await s.DeleteAsync(id, version, ct).ConfigureAwait(false))
                : Results.ValidationProblem(new Dictionary<string, string[]> { ["rowVersion"] = ["errors.data.row_version_required"] }, title: "errors.data.row_version_required"), ct)),
            "record_action", table, HomeLayoutPermissions.Update);

        app.MapGet("/api/kernel/home", (IHomeLayoutService s, IPermissionChecker p, CancellationToken ct) =>
                RunAsync(p, IdentityPermissions.SelfManage, async () => Results.Ok(await s.MineAsync(ct).ConfigureAwait(false)), ct))
            .WithTags("kernel.home")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false));
        return app;
    }

    private static async Task<IResult> RunAsync(IPermissionChecker permissions, string permission, Func<Task<IResult>> action, CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false)
            ? await action().ConfigureAwait(false)
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");

    // A set-up reaches the people of every company, so a change asks for the right for all companies (R-2830).
    private static Task<IResult> ChangeAsync(ICallerAccess caller, IPermissionChecker permissions, Func<Task<IResult>> action, CancellationToken cancellationToken) =>
        RunAsync(permissions, HomeLayoutPermissions.Update, async () =>
            await caller.CoversCompanyAsync(HomeLayoutPermissions.Update, null, cancellationToken).ConfigureAwait(false)
                ? await action().ConfigureAwait(false)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"), cancellationToken);

    private static IResult Answer(HomeOutcome outcome) => outcome switch
    {
        { View: { } view } => Results.Ok(view),
        { Field: { } field } => Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [outcome.ErrorKey!] }, statusCode: outcome.Status, title: outcome.ErrorKey),
        _ => Results.Problem(statusCode: outcome.Status, title: outcome.ErrorKey),
    };

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));
}
