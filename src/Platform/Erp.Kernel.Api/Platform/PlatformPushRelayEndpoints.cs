using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

/// <summary>Limits raised on request for one relay licence (R-771); an empty value goes back to the relay's setting.</summary>
public sealed record PushRelayLimitsBody(int? RatePerMinute, int? RatePerDay, string? Reason);

/// <summary>A registration window for a licence code (review S1.77 H1): 1 to 72 hours, with a reason.</summary>
public sealed record PushRelayWindowBody(string? LicenceCode, int? Hours, string? Reason);

public static partial class PlatformEndpoints
{
    /// <summary>
    /// The console's push relay page (slice S1.77a Build item 3; R-778): reads need <c>platform.push_relay.read</c>; block, the unblock request, revoking a key
    /// and limits need <c>platform.push_relay.manage</c>; the unblock itself is approved by a second platform admin on the requests page. Console hosts only.
    /// </summary>
    private static void MapPushRelayEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.PushRelayRead;
        const string Manage = PlatformPermissions.PushRelayManage;
        Signed(api.MapGet("/push-relay", (IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.push_relay.list", ct: ct, run: async caller =>
            Results.Ok(await s.ListAsync(caller, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/push-relay/licences/{id:guid}", (Guid id, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.push_relay.view", ct: ct, run: async caller =>
            await s.GetAsync(caller, id, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapPost("/push-relay/licences/{id:guid}/block", (Guid id, PlatformReasonRequest body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.block", ct: ct, run: async caller =>
            RelayResult(await s.BlockAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Manage);
        Signed(api.MapPost("/push-relay/licences/{id:guid}/unblock-request", (Guid id, PlatformReasonRequest body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.unblock_request", ct: ct, run: async caller =>
            RelayResult(await s.AskUnblockAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Manage);
        Signed(api.MapPost("/push-relay/licences/{id:guid}/limits", (Guid id, PushRelayLimitsBody body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.limits", ct: ct, run: async caller =>
            RelayResult(await s.SetLimitsAsync(caller, id, body.RatePerMinute, body.RatePerDay, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Manage);
        Signed(api.MapPost("/push-relay/windows", (PushRelayWindowBody body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.window_open", ct: ct, run: async caller =>
            RelayResult(await s.OpenWindowAsync(caller, body.LicenceCode, body.Hours, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Manage);
        Signed(api.MapPost("/push-relay/windows/{id:guid}/close", (Guid id, PlatformReasonRequest body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.window_close", ct: ct, run: async caller =>
            RelayResult(await s.CloseWindowAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Manage);
        Signed(api.MapPost("/push-relay/keys/{id:guid}/revoke", (Guid id, PlatformReasonRequest body, IPlatformPushRelay s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.push_relay.revoke_key", ct: ct, run: async caller =>
            RelayResult(await s.RevokeKeyAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Manage);
    }

    private static IResult RelayResult(PushRelayConsoleResult result, int okStatus) =>
        result.Done ? Results.Json(new { detail = result.Detail, requestId = result.RequestId, window = result.Window }, statusCode: okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(result.Error is PushRelayConsoleErrors.AlreadyBlocked or PushRelayConsoleErrors.NotBlocked or PushRelayConsoleErrors.KeyAlreadyRevoked or PlatformRequestErrors.AlreadyOpen
            or PushRelayConsoleErrors.WindowNotOpen
            ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest, result.Error ?? PlatformErrors.InvalidRequest);
}
