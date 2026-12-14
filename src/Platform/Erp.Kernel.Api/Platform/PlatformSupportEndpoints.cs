using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

public static partial class PlatformEndpoints
{
    /// <summary>
    /// Support grants on the console (FR-KRN-TEN-12, FR-ADM-PLT-09; slice S1.63b Build item 10, R-760): reads need <c>platform.support.read</c>; asking, opening and
    /// withdrawing need <c>platform.support.request</c> (support staff); only the person who asked opens or withdraws a grant. Console hosts only.
    /// </summary>
    private static void MapSupportEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.SupportRead;
        const string Ask = PlatformPermissions.SupportRequest;
        Signed(api.MapGet("/support-grants", (string? code, IPlatformSupport s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.support.list", ct: ct, run: async caller =>
            Results.Ok(new { items = await s.ListAsync(caller, code, ct).ConfigureAwait(false) }))), "action", Read);
        Signed(api.MapPost("/customers/{code}/support-grants", (string code, PlatformSupportBody body, IPlatformSupport s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Ask, "platform.support.request", ct: ct, run: async caller =>
            SupportAnswer(await s.RequestAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Ask);
        Signed(api.MapPost("/support-grants/{id:guid}/open", (Guid id, IPlatformSupport s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Ask, "platform.support.open", ct: ct, run: async caller =>
            SupportAnswer(await s.OpenAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Ask);
        Signed(api.MapPost("/support-grants/{id:guid}/withdraw", (Guid id, IPlatformSupport s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Ask, "platform.support.withdraw", ct: ct, run: async caller =>
            SupportAnswer(await s.WithdrawAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Ask);
    }

    private static IResult SupportAnswer(PlatformSupportResult result, int okStatus) =>
        result.Done ? Results.Json(result.Token is { } token ? new { grant = result.Grant, token = token.Token, host = token.Host, expiresAt = token.ExpiresAt } : (object?)result.Grant, statusCode: okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(result.Error switch
        {
            PlatformSupportErrors.NotYours => StatusCodes.Status403Forbidden,
            PlatformSupportErrors.NotApproved or PlatformSupportErrors.State => StatusCodes.Status409Conflict,
            PlatformSupportErrors.Unreachable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status400BadRequest,
        }, result.Error ?? PlatformErrors.InvalidRequest);
}
