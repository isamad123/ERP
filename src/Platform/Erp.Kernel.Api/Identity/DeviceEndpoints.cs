using System.Security.Claims;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Identity;

/// <summary>What the app sends about its phone with a sign-in step or a refresh (slice S1.61a). Never sent by a browser.</summary>
public sealed record MobileDeviceRequest(string? InstallId, string? Platform, string? AppVersion, string? OsVersion = null, string? Model = null,
    IReadOnlyDictionary<string, bool>? RiskSignals = null, DateTimeOffset? DeviceTime = null)
{
    public MobileDeviceInfo ToInfo() => new(InstallId, Platform, AppVersion, OsVersion, Model, RiskSignals, DeviceTime);
}

/// <summary>A phone confirms it erased the app's data after a revoke, with the refresh token of the ended session (slice S1.61a Build item 4).</summary>
public sealed record WipeConfirmRequest(string? RefreshToken);

/// <summary>A reason for a decision on a phone.</summary>
public sealed record DeviceReasonRequest(string? Reason);

/// <summary>
/// The device registry's endpoints (slice S1.61a Build items 1 to 5; FR-KRN-SYN-01, SYN-09, SYN-12, IAM-19, INT-11, FR-HRM-MOB-24 to MOB-28): the person's own
/// phones (<c>/api/iam/me/devices</c>), the administrators' list and decisions (<c>/api/iam/devices</c>), step-up (<c>/api/iam/step-up</c>) and the app's policy
/// (<c>/api/kernel/mobile/policy</c>). All are gated by the mobile entitlement key (<see cref="MobileCodes.Entitlement"/>): for a customer without it they answer
/// like paths that do not exist. The customer comes from the host only. The installation identifier is never part of an answer.
/// </summary>
public static class DeviceEndpoints
{
    private const string Resource = "iam.devices";

    /// <summary>Shutting out a lost phone does not wait for the licence to be renewed (S1.99): it works for a read-only customer, never for a locked one.</summary>
    private static readonly AllowedWhenReadOnlyNotLockedMetadata Always = new();

    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var mobile = new EntitlementMetadata(MobileCodes.Entitlement, EntitlementMetadata.KernelModule);

        Self(app.MapGet("/api/iam/me/devices", (IDeviceService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            AsSelfAsync(p, http, async (user, _, device) => Results.Ok(await s.ListMineAsync(user, device, ct).ConfigureAwait(false)), ct)), mobile);
        Self(app.MapPost("/api/iam/me/devices/{id:guid}/revoke", (Guid id, DeviceReasonRequest? body, IDeviceService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            AsSelfAsync(p, http, async (user, _, _) => await s.RevokeMineAsync(user, id, body?.Reason, ct).ConfigureAwait(false) ? Results.NoContent() : NotFound(), ct)), mobile, Always);
        Self(app.MapPost("/api/iam/step-up", (ReauthRequest body, IAccountService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            AsSelfAsync(p, http, async (user, session, _) => Results.Ok(await s.StepUpAsync(user, session, new Reauthentication(body.CurrentPassword, body.Code), ct).ConfigureAwait(false)), ct)),
            mobile, new AllowedWhenReadOnlyNotLockedMetadata()); // S1.76b (R-1979 (1)): a read-only customer takes a sign-in, so it takes this too
        Self(app.MapGet("/api/kernel/mobile/policy", (IMobilePolicyService s, IPermissionChecker p, HttpContext http, CancellationToken ct) =>
            AsSelfAsync(p, http, async (user, _, device) => Results.Ok(await s.GetAsync(user, device, ct).ConfigureAwait(false)), ct)), mobile);

        var g = app.MapGroup("/api/iam/devices").WithTags(Resource);
        Admin(g.MapGet("/", ([FromQuery] Guid? userId, [FromQuery] string? state, [FromQuery] bool? flagged, [FromQuery] bool? wipeUnconfirmed, [FromQuery] Guid? after, [FromQuery] int? limit,
            IDeviceService s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.ListAsync(new DeviceFilter(userId, state, flagged, wipeUnconfirmed, after, limit ?? 50), ct).ConfigureAwait(false)))), "catalog", DevicePermissions.Read, mobile);
        Admin(g.MapGet("/{id:guid}", (Guid id, IDeviceService s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action", DevicePermissions.Read, mobile);
        Admin(g.MapPost("/{id:guid}/trust", (Guid id, DeviceReasonRequest? body, IDeviceService s, CancellationToken ct) =>
            RunAsync(async () => Decision(await s.TrustAsync(id, body?.Reason, ct).ConfigureAwait(false)))), "record_action", DevicePermissions.Manage, mobile);
        Admin(g.MapPost("/{id:guid}/block", (Guid id, DeviceReasonRequest? body, IDeviceService s, CancellationToken ct) =>
            RunAsync(async () => Decision(await s.BlockAsync(id, body?.Reason, ct).ConfigureAwait(false)))), "record_action", DevicePermissions.Manage, mobile, Always);
        Admin(g.MapPost("/{id:guid}/revoke", (Guid id, DeviceReasonRequest? body, IDeviceService s, CancellationToken ct) =>
            RunAsync(async () => Decision(await s.RevokeAsync(id, body?.Reason, ct).ConfigureAwait(false)))), "record_action", DevicePermissions.Manage, mobile, Always);
        return app;
    }

    /// <summary>
    /// The phone's wipe confirmation (anonymous: its session has ended; proven by that session's refresh token). Not gated by the licence: a revoked phone must
    /// always be able to confirm that it erased the customer's data.
    /// </summary>
    public static IEndpointRouteBuilder MapDeviceAuthEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/api/iam/auth/device-wipe", async (WipeConfirmRequest body, IAuthenticationService s, CancellationToken ct) =>
                await s.ConfirmWipeAsync(body.RefreshToken, ct).ConfigureAwait(false) ? Results.NoContent() : Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: IdentityEndpoints.SignInFailed))
            .AllowAnonymous().WithTags("iam.auth")
            .WithMetadata(new IdentityEndpointMetadata("anonymous", null, AllowedWhenReadOnly: true), new AllowedWhenLockedMetadata(), new UncountedSignInMetadata());
        return app;
    }

    private static IResult Decision(DeviceDecision decision) =>
        decision.PendingRequestId is { } request ? Results.Accepted(value: new { outcome = "pending", requestId = request }) : Results.NoContent();

    private static async Task<IResult> AsSelfAsync(IPermissionChecker permissions, HttpContext http, Func<Guid, Guid, Guid?, Task<IResult>> action, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var user) || !Guid.TryParse(http.User.FindFirstValue("sid"), out var session))
        {
            return Results.Unauthorized();
        }

        if (!await permissions.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: IdentityEndpoints.Forbidden);
        }

        Guid? device = Guid.TryParse(http.User.FindFirstValue(MobileCodes.DeviceClaim), out var d) ? d : null;
        return await RunAsync(() => action(user, session, device)).ConfigureAwait(false);
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (DeviceRequestException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
        catch (ReauthenticationFailedException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: IdentityEndpoints.InvalidRequest, extensions: new Dictionary<string, object?> { ["errors"] = new[] { IdentityEndpoints.ReauthenticationFailed } });
        }
        catch (PasswordHasherBusyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: IdentityEndpoints.Busy, extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = 5 });
        }
    }

    private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: IdentityEndpoints.NotFound);

    private static void Self(RouteHandlerBuilder endpoint, params object[] metadata) =>
        endpoint.WithTags("iam.me").WithMetadata([new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: false), .. metadata]);

    private static void Admin(RouteHandlerBuilder endpoint, string kind, string permission, params object[] metadata) =>
        endpoint.WithMetadata([new AccessEndpointMetadata(kind, Resource, permission), .. metadata]);
}

/// <summary>
/// The per-request check of device-bound sessions (slice S1.61a rules: revoked or blocked phones are refused on every request, not only at sign-in). A token
/// that names a phone (claim <c>did</c>) passes only while its session is live and its own, the phone is neither revoked (401 with the wipe answer) nor
/// blocked (403), its app is not below the lowest version (426) and the customer still holds the mobile licence (403). A browser's token passes while its session is live, its account open and the last day of the account not over (S1.94b, X2).
/// </summary>
public static class DeviceSessionPipeline
{
    private static bool IsSignOut(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && string.Equals(request.Path.Value, "/api/iam/auth/sign-out", StringComparison.OrdinalIgnoreCase);

    /// <summary>Call after <c>UseAuthentication</c> and the token's customer check.</summary>
    public static IApplicationBuilder UseErpDeviceSessions(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            var claim = context.User.FindFirstValue(MobileCodes.DeviceClaim);
            if (claim is null || context.User.Identity?.IsAuthenticated != true)
            {
                // S1.94b, X2 (R-3342): a browser whose session was ended, or whose person was locked, disabled or is past the last day, gets the answer of an ended session. Signing out still works.
                if (context.User.Identity?.IsAuthenticated == true && !IsSignOut(context.Request) && Guid.TryParse(context.User.FindFirstValue("sub"), out var person)
                    && context.RequestServices.GetService(typeof(ITenantContext)) is ITenantContext { IsResolved: true }
                    && await ((IAccountRequestChecker)context.RequestServices.GetService(typeof(IAccountRequestChecker))!).HasEndedAsync(person,
                        Guid.TryParse(context.User.FindFirstValue("sid"), out var own) ? own : null, context.RequestAborted).ConfigureAwait(false))
                {
                    await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: DeviceRefusals.SessionEnded).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }

                await next(context).ConfigureAwait(false);
                return;
            }

            if (!Guid.TryParse(claim, out var device) || !Guid.TryParse(context.User.FindFirstValue("sub"), out var user) || !Guid.TryParse(context.User.FindFirstValue("sid"), out var session))
            {
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: DeviceRefusals.SessionEnded).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            var services = context.RequestServices;
            var check = await ((IDeviceRequestChecker)services.GetService(typeof(IDeviceRequestChecker))!).CheckAsync(user, session, device, context.RequestAborted).ConfigureAwait(false);
            if (check.Outcome == DeviceRequestOutcome.NotLicensed && IsSignOut(context.Request))
            {
                await next(context).ConfigureAwait(false); // a phone can always sign out, also once the mobile licence has lapsed (review S1.61a L4)
                return;
            }

            var refusal = check.Outcome switch
            {
                DeviceRequestOutcome.SessionEnded => (StatusCodes.Status401Unauthorized, DeviceRefusals.SessionEnded),
                DeviceRequestOutcome.WipeRequired => (StatusCodes.Status401Unauthorized, DeviceRefusals.WipeRequired),
                DeviceRequestOutcome.Blocked => (StatusCodes.Status403Forbidden, DeviceRefusals.Blocked),
                DeviceRequestOutcome.UpdateRequired => (StatusCodes.Status426UpgradeRequired, DeviceRefusals.UpdateRequired),
                DeviceRequestOutcome.NotLicensed => (StatusCodes.Status403Forbidden, DeviceRefusals.NotLicensed),
                _ => ((int Status, string Title)?)null,
            };
            if (refusal is { } r)
            {
                await Results.Problem(statusCode: r.Item1, title: r.Item2,
                    extensions: check.MinVersion is { } min ? new Dictionary<string, object?> { ["minVersion"] = min } : null).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            ((CurrentDeviceSession)services.GetService(typeof(CurrentDeviceSession))!).Bind(user, session, device, check.TrustState!, check.StepUpAt);
            await next(context).ConfigureAwait(false);
        });
    }
}
