using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// <c>GET /api/kernel/me</c> (slice S1.12b, S1.12 ruling Q9; contract "Session context API"): who is signed in, for the web
/// shell. Any signed-in person (permission <c>iam.self.manage</c>, held by every baseline role), also while the licence is
/// locked or the customer suspended, so the shell can show the locked page. <c>companyId</c> only chooses the company layer
/// of the number settings and is ignored unless it is one of the person's own companies.
/// </summary>
public static class SessionContextEndpoints
{
    public static IEndpointRouteBuilder MapSessionContextEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/api/kernel/me", async ([FromQuery] Guid? companyId, ISessionContextService service, IPermissionChecker permissions, Erp.Kernel.Contracts.Access.SupportGrantContext support, CancellationToken ct) =>
                (support.IsBound || await permissions.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false)) // S1.63b: a support session sees its own context
                    && await service.GetAsync(companyId, ct).ConfigureAwait(false) is { } me
                    ? Results.Ok(me)
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.me")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false), new AllowedWhenLockedMetadata());
        // Slice S1.78b (web menu as data): the screens of the licensed modules, in menu order, for the same people as /me; the shell
        // still shows each entry only when the person holds its permission.
        // S1.90 (R-2736): a screen that names a setting is left out while the setting is off in all of the person's companies.
        app.MapGet("/api/kernel/menu", async (MenuCatalog menu, ILicenceService licence, IPermissionChecker permissions, ISessionContextService service, ISettings settings,
                Erp.Kernel.Contracts.Access.SupportGrantContext support, CancellationToken ct) =>
                support.IsBound || await permissions.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false)
                    ? Results.Ok(new
                    {
                        screens = await menu.ForAsync((await licence.CapabilitiesAsync(ct).ConfigureAwait(false)).Features, async key =>
                        {
                            foreach (var company in (await service.GetAsync(null, ct).ConfigureAwait(false))?.Companies ?? [])
                            {
                                if ((await settings.GetAsync(key, new SettingContext(company.Id, null), ct).ConfigureAwait(false)).Value.ValueKind == System.Text.Json.JsonValueKind.True)
                                {
                                    return true;
                                }
                            }

                            return false;
                        }).ConfigureAwait(false),
                    })
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.menu")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false), new AllowedWhenLockedMetadata());
        return app;
    }
}
