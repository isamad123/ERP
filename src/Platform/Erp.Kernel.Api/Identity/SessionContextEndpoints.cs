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
        app.MapGet("/api/kernel/me", async ([FromQuery] Guid? companyId, EndpointDataSource endpoints, ISessionContextService service, IPermissionChecker permissions, ICallerAccess caller, Erp.Kernel.Contracts.Access.SupportGrantContext support, CancellationToken ct) =>
                (support.IsBound || await StartsAsync(permissions, ct).ConfigureAwait(false)) // S1.63b: a support session sees its own context
                    && await service.GetAsync(companyId, ct).ConfigureAwait(false) is { } me
                    ? Results.Ok(await OfferedAsync(me, endpoints, caller, ct).ConfigureAwait(false))
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.me")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false), new AllowedWhenLockedMetadata()).OpenToLeavers();
        // Slice S1.78b (web menu as data): the screens of the licensed modules, in menu order, for the same people as /me; the shell
        // still shows each entry only when the person holds its permission.
        // S1.90 (R-2736): a screen that names a setting is left out while the setting is off in all of the person's companies.
        // G24 (R-3861): a person who left and has the limited sign-in gets the screens for leavers and no other.
        app.MapGet("/api/kernel/menu", async (MenuCatalog menu, ILicenceService licence, IPermissionChecker permissions, ISessionContextService service, ISettings settings,
                Erp.Kernel.Contracts.Access.SupportGrantContext support, ILeaverRequestChecker leavers, ICurrentActor actor, CancellationToken ct) =>
                support.IsBound || await StartsAsync(permissions, ct).ConfigureAwait(false)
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
                        }, !support.IsBound && await leavers.CheckAsync(actor.UserId, ct).ConfigureAwait(false) != LeaverRequest.None).ConfigureAwait(false),
                    })
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.menu")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false), new AllowedWhenLockedMetadata()).OpenToLeavers();
        return app;
    }

    /// <summary>Whether the account may start the program: everybody who manages their own account, and the account of a shared screen (G1, R-3269).</summary>
    internal static async Task<bool> StartsAsync(IPermissionChecker permissions, CancellationToken ct) =>
        await permissions.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false) || await permissions.HasPermissionAsync(IdentityPermissions.SharedScreen, ct).ConfigureAwait(false);

    /// <summary>
    /// S1.94 (R-2861): a permission that opens nothing but changes of the whole customer is left out for a person who holds it for some companies only, so the web shows no button the server
    /// refuses. One that also reads, or changes something of a company, stays; so does every one while the customer has a single company (R-2981): the server's own check decides.
    /// </summary>
    private static async Task<SessionContextView> OfferedAsync(SessionContextView me, EndpointDataSource endpoints, ICallerAccess caller, CancellationToken ct)
    {
        if (me.Permissions.All(p => p.Companies is null))
        {
            return me;
        }

        var wide = new HashSet<string>(StringComparer.Ordinal);
        var other = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints.Endpoints)
        {
            var everything = endpoint.Metadata.GetMetadata<CustomerWideMetadata>() is not null;
            foreach (var permission in endpoint.Metadata.GetOrderedMetadata<IPermissionEndpointMetadata>().Select(m => m.Permission).OfType<string>())
            {
                (everything ? wide : other).Add(permission);
            }
        }

        wide.ExceptWith(other);
        var kept = new List<PermissionGrantView>();
        foreach (var grant in me.Permissions)
        {
            if (grant.Companies is null || !wide.Contains(grant.Code) || await caller.CoversCompanyAsync(grant.Code, null, ct).ConfigureAwait(false))
            {
                kept.Add(grant);
            }
        }

        return me with { Permissions = kept };
    }
}
