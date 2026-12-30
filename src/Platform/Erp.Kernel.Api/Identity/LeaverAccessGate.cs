using System.Security.Claims;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// The gate of a leaver's sign-in (gap part G24, R-3861, R-3862): every address that needs a sign-in refuses a person who left with 403, unless it is marked <see cref="OpenToLeaversMetadata"/>. Nothing
/// has to be remembered for a new address: without the mark it is closed. Addresses that need no sign-in (the sign-in itself, the public pages) are nobody's and stay as they are.
/// </summary>
public static class LeaverAccessGate
{
    /// <summary>Call after <see cref="DeviceSessionPipeline.UseErpDeviceSessions"/>, before anything reads for the person.</summary>
    public static IApplicationBuilder UseErpLeaverAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (context.GetEndpoint() is { } endpoint && NeedsSignIn(endpoint)
                && context.User.Identity?.IsAuthenticated == true && Guid.TryParse(context.User.FindFirstValue("sub"), out var person)
                && context.RequestServices.GetService(typeof(ITenantContext)) is ITenantContext { IsResolved: true })
            {
                var leaver = await ((ILeaverRequestChecker)context.RequestServices.GetService(typeof(ILeaverRequestChecker))!).CheckAsync(person, context.RequestAborted).ConfigureAwait(false);
                if (leaver == LeaverRequest.Ended)
                {
                    await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: DeviceRefusals.SessionEnded).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }

                if (leaver == LeaverRequest.Limited && endpoint.Metadata.GetMetadata<OpenToLeaversMetadata>() is null)
                {
                    await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ILeaverRequestChecker.Closed).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        });
    }

    /// <summary>Whether the address belongs to somebody signed in; anything else answers everybody alike.</summary>
    public static bool NeedsSignIn(Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null;
    }

    /// <summary>Marks an address as open to a leaver's sign-in.</summary>
    public static TBuilder OpenToLeavers<TBuilder>(this TBuilder endpoint)
        where TBuilder : IEndpointConventionBuilder => endpoint.WithMetadata(new OpenToLeaversMetadata());
}
