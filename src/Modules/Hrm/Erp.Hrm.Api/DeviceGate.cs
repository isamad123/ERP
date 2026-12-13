using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Api;

/// <summary>
/// HR functions a phone must be trusted for, or that ask the person to prove the password again, through the kernel's gate (slice S1.61a Build items 2 and 3;
/// FR-HRM-MOB-25, MOB-61, MOB-81, MSEC-09). A browser session passes untouched; the endpoint's own permission, scope and field rules apply after the gate.
/// </summary>
public static class DeviceGate
{
    /// <summary>Viewing a payslip or its file (FR-HRM-MOB-81).</summary>
    public const string PayslipView = "hrm.payslip.view";

    /// <summary>Revealing a bank account in full (FR-HRM-MOB-61).</summary>
    public const string BankAccountReveal = "hrm.bank_account.reveal";

    /// <summary>Revealing a statutory registration number in full (review S1.61a M1: personal, restricted, the same exposure as an account number).</summary>
    public const string RegistrationReveal = "hrm.registration.reveal";

    /// <summary>Asks the kernel's device gate for <paramref name="functionCode"/> before the endpoint runs; a refusal is 403 with the gate's key.</summary>
    public static RouteHandlerBuilder RequireDeviceGate(this RouteHandlerBuilder endpoint, string functionCode)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.WithMetadata(new DeviceGateMetadata(functionCode)).AddEndpointFilter(async (context, next) =>
        {
            var gate = context.HttpContext.RequestServices.GetRequiredService<IDeviceSessionGate>();
            var result = await gate.CheckAsync(functionCode, context.HttpContext.RequestAborted).ConfigureAwait(false);
            return result.Allowed
                ? await next(context).ConfigureAwait(false)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: result.ErrorKey, extensions: new Dictionary<string, object?> { ["function"] = functionCode });
        });
    }
}
