using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// The phone check of pay for the kernel's own addresses (R-2680; the HR module has its <c>DeviceGate</c>): an address that may answer a person's pay asks it before it runs. A browser passes untouched; the
/// address's own permission and field rules apply after it.
/// </summary>
public static class PayGate
{
    public static RouteHandlerBuilder RequirePayGate(this RouteHandlerBuilder endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.WithMetadata(new DeviceGateMetadata(MobileCodes.PayFunction)).AddEndpointFilter(async (context, next) =>
            await WithoutPermissionAsync(context.HttpContext).ConfigureAwait(false)
                ? await next(context).ConfigureAwait(false)
                : await RefusalAsync(context.HttpContext).ConfigureAwait(false) ?? await next(context).ConfigureAwait(false));
    }

    /// <summary>
    /// The same check decided per request (R-2698): what the generated addresses of <paramref name="group"/> answer is pay from the moment the customer says so, and the generator cannot know that. Asks
    /// <see cref="ResourceAccess.HoldsPay"/> with the classes in force. An address that asks by its design does so itself; without a class of the customer's own nothing is looked up.
    /// </summary>
    /// <param name="group">The addresses.</param>
    /// <param name="resource">For addresses written by hand: the table they answer. Null: the generated addresses of the group, each by its own table.</param>
    public static RouteGroupBuilder AskWherePayIsClassed(this RouteGroupBuilder group, string? resource = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (FieldClassOverlay.Current is { IsEmpty: false } && http.GetEndpoint()?.Metadata is { } metadata && metadata.GetMetadata<DeviceGateMetadata>() is null
                && Asked(metadata, resource) is var (table, permission)
                && http.RequestServices.GetRequiredService<ResourceCatalog>().Find(table) is { HoldsPay: true }
                // Without the right the address gives its ordinary refusal, whatever the phone's state.
                && await http.RequestServices.GetRequiredService<IPermissionChecker>().HasPermissionAsync(permission, http.RequestAborted).ConfigureAwait(false)
                && await RefusalAsync(http).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            return await next(context).ConfigureAwait(false);
        });
    }

    private static (string Table, string Permission)? Asked(EndpointMetadataCollection metadata, string? resource) =>
        resource is not null
            ? metadata.GetMetadata<AccessEndpointMetadata>() is { } hand ? (resource, hand.Permission) : null
            : metadata.GetMetadata<GeneratedEndpointMetadata>() is { } generated ? (generated.Resource, generated.Permission) : null;

    /// <summary>
    /// A generated address asks exactly the permission of its metadata, so a caller without it goes on to the ordinary refusal, whatever the phone's state (as in the HR module's <c>DeviceGate</c>). At a
    /// hand-written address the phone check always comes first.
    /// </summary>
    private static async Task<bool> WithoutPermissionAsync(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<GeneratedEndpointMetadata>() is { } generated
        && !await http.RequestServices.GetRequiredService<IPermissionChecker>().HasPermissionAsync(generated.Permission, http.RequestAborted).ConfigureAwait(false);

    /// <summary>The refusal of a phone that has not passed the check, or null.</summary>
    internal static async Task<IResult?> RefusalAsync(HttpContext http) =>
        await http.RequestServices.GetRequiredService<IDeviceSessionGate>().CheckAsync(MobileCodes.PayFunction, http.RequestAborted).ConfigureAwait(false) is { Allowed: false } refused
            ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: refused.ErrorKey, extensions: new Dictionary<string, object?> { ["function"] = MobileCodes.PayFunction }) : null;
}
