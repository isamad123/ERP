using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
            await RefusalAsync(context.HttpContext).ConfigureAwait(false) ?? await next(context).ConfigureAwait(false));
    }

    /// <summary>The refusal of a phone that has not passed the check, or null.</summary>
    internal static async Task<IResult?> RefusalAsync(HttpContext http) =>
        await http.RequestServices.GetRequiredService<IDeviceSessionGate>().CheckAsync(MobileCodes.PayFunction, http.RequestAborted).ConfigureAwait(false) is { Allowed: false } refused
            ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: refused.ErrorKey, extensions: new Dictionary<string, object?> { ["function"] = MobileCodes.PayFunction }) : null;
}
