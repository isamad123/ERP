using System.Globalization;
using System.Security.Claims;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Audit;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

public sealed record PlatformSignInRequest(string? Email, string? Password);

public sealed record PlatformMfaRequest(string? ChallengeToken, string? Code);

/// <summary>A refresh; the console (header <c>X-Erp-Client: web</c>) sends <c>{}</c> and the token travels in its HttpOnly cookie.</summary>
public sealed record PlatformRefreshRequest(string? RefreshToken);

public sealed record PlatformActivationRequest(string? Token);

public sealed record PlatformActivationCompleteRequest(string? Token, string? NewPassword, Guid DeviceId, string? Code);

public sealed record PlatformUserCreateRequest(string? Email, string? DisplayName, string? Role);

public sealed record PlatformRoleRequest(string? Role, string? Reason);

public sealed record PlatformStatusRequest(string? Status, string? Reason);

public sealed record PlatformReasonRequest(string? Reason);

/// <summary>The answer of every sign-in step; only the outcome's fields are set (a browser gets no refresh token in the body).</summary>
public sealed record PlatformAuthResponse(string Outcome, string? AccessToken = null, DateTimeOffset? AccessTokenExpiresAt = null, string? RefreshToken = null,
    Guid? SessionId = null, string? ChallengeToken = null, int? IdleTimeoutMinutes = null);

public sealed record PlatformMeResponse(Guid Id, string Email, string DisplayName, string Role, IReadOnlyList<string> Permissions, int IdleTimeoutMinutes);

public sealed record PlatformActivationLink(string Url, DateTimeOffset ExpiresAt);

public sealed record PlatformUserResponse(PlatformUserRow User, PlatformActivationLink? ActivationLink);

/// <summary>
/// Endpoints of the vendor platform console (slice S1.17a; FR-ADM-PLT-10; rulings Q1 to Q4), under <c>/api/platform</c>.
/// They answer only on the platform host names (tenant resolution refuses them elsewhere) and only to platform tokens
/// (scheme <see cref="Scheme"/>: the console's own key and audience). Every authenticated request checks the platform session
/// again (idle 15 minutes, absolute 8 hours, person active) and the role's permission; refusals are audited. Error titles are
/// localization keys. Nothing here reads a customer's database.
/// </summary>
public static class PlatformEndpoints
{
    public const string Scheme = "Platform";
    public const string RefreshCookie = "__Secure-erp_prt";
    public const string CookiePath = "/api/platform/auth";

    public static IEndpointRouteBuilder MapPlatformEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var auth = app.MapGroup("/api/platform/auth").WithTags("platform.auth");
        Anonymous(auth.MapPost("/sign-in", async (PlatformSignInRequest body, IPlatformSignIn s, HttpContext http, CancellationToken ct) =>
            Answer(await s.SignInAsync(body.Email, body.Password, Request(http), ct).ConfigureAwait(false), http)));
        Anonymous(auth.MapPost("/mfa", async (PlatformMfaRequest body, IPlatformSignIn s, HttpContext http, CancellationToken ct) =>
            Answer(await s.CompleteMfaAsync(body.ChallengeToken, body.Code, Request(http), ct).ConfigureAwait(false), http)));
        Anonymous(auth.MapPost("/refresh", async (PlatformRefreshRequest body, IPlatformSignIn s, HttpContext http, CancellationToken ct) =>
            Answer(await s.RefreshAsync(IsBrowser(http) ? Cookie(http) : body.RefreshToken, Request(http), ct).ConfigureAwait(false), http)));
        Anonymous(auth.MapPost("/activation", async (PlatformActivationRequest body, IPlatformSignIn s, CancellationToken ct) =>
            await s.StartActivationAsync(body.Token, ct).ConfigureAwait(false) is { } enrolment ? Results.Ok(enrolment) : Failed()));
        Anonymous(auth.MapPost("/activation/complete", async (PlatformActivationCompleteRequest body, IPlatformSignIn s, HttpContext http, CancellationToken ct) =>
            Answer(await s.CompleteActivationAsync(body.Token, body.NewPassword, body.DeviceId, body.Code, Request(http), ct).ConfigureAwait(false), http)));
        Signed(auth.MapPost("/sign-out", (IPlatformSignIn s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, null, "platform.sign_out", ct: ct, run: async caller =>
        {
            await s.SignOutAsync(caller.UserId, caller.SessionId, Request(http), ct).ConfigureAwait(false);
            if (IsBrowser(http))
            {
                http.Response.Cookies.Delete(RefreshCookie, CookieOptions());
            }

            return Results.NoContent();
        })), "self", null);

        var api = app.MapGroup("/api/platform").WithTags("platform");
        Signed(api.MapGet("/me", (HttpContext http, CancellationToken ct) => AsCallerAsync(http, null, "platform.me", ct: ct, run: caller =>
            Task.FromResult(Results.Ok(new PlatformMeResponse(caller.UserId, caller.Email, caller.DisplayName, caller.Role, PlatformRoles.PermissionsOf(caller.Role), PlatformSignInPolicy.IdleMinutes))))),
            "self", null);

        const string Manage = PlatformPermissions.UsersManage;
        Signed(api.MapGet("/users", (IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.list", ct: ct, run: async caller =>
            Results.Ok(await s.ListAsync(caller, Request(http), ct).ConfigureAwait(false)))), "action", Manage);
        Signed(api.MapPost("/users", (PlatformUserCreateRequest body, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.create", ct: ct, run: async caller =>
        {
            var result = await s.CreateAsync(caller, body.Email, body.DisplayName, body.Role, Request(http), ct).ConfigureAwait(false);
            return result.Done ? Results.Created($"/api/platform/users/{result.User!.Id}", new PlatformUserResponse(result.User, Link(http, result.Activation))) : Refusal(result);
        })), "action", Manage);
        Signed(api.MapPost("/users/{id:guid}/role", (Guid id, PlatformRoleRequest body, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.role", ct: ct, run: async caller =>
            UserResult(await s.ChangeRoleAsync(caller, id, body.Role, body.Reason, Request(http), ct).ConfigureAwait(false), http))), "action", Manage);
        Signed(api.MapPost("/users/{id:guid}/status", (Guid id, PlatformStatusRequest body, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.status", ct: ct, run: async caller =>
            UserResult(await s.ChangeStatusAsync(caller, id, body.Status, body.Reason, Request(http), ct).ConfigureAwait(false), http))), "action", Manage);
        Signed(api.MapPost("/users/{id:guid}/reset-sign-in", (Guid id, PlatformReasonRequest body, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.reset_sign_in", ct: ct, run: async caller =>
            UserResult(await s.ResetSignInAsync(caller, id, body.Reason, Request(http), ct).ConfigureAwait(false), http))), "action", Manage);
        Signed(api.MapPost("/users/{id:guid}/activation-link", (Guid id, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.activation_link", ct: ct, run: async caller =>
            UserResult(await s.NewActivationLinkAsync(caller, id, Request(http), ct).ConfigureAwait(false), http))), "action", Manage);

        const string Audit = PlatformPermissions.AuditRead;
        Signed(api.MapGet("/audit", (string? from, string? to, Guid? userId, string? action, string? outcome, string? tenant, string? before, Guid? beforeId, int? limit,
            IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Audit, "platform.audit.search", ct: ct, run: async caller =>
            {
                if (!TryInstant(from, out var fromAt) || !TryInstant(to, out var toAt) || !TryInstant(before, out var beforeAt)
                    || outcome is not (null or "success" or "refused" or "failed") || action is { Length: > 80 } || tenant is { Length: > 40 })
                {
                    return Problem(StatusCodes.Status400BadRequest, PlatformErrors.InvalidRequest);
                }

                return Results.Ok(await s.AuditAsync(caller, new PlatformAuditQuery(fromAt, toAt, userId, action, outcome, tenant, beforeAt, beforeId, limit ?? 50), Request(http), ct).ConfigureAwait(false));
            })), "action", Audit);
        return app;
    }

    /// <summary>The caller's address, the request's correlation id (S1.07 middleware) and browser, for the platform audit.</summary>
    public static PlatformRequestInfo Request(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var info = AuditCorrelation.Of(http);
        var agent = http.Request.Headers.UserAgent.ToString();
        return new PlatformRequestInfo(info?.IpAddress ?? http.Connection.RemoteIpAddress?.ToString(), info?.CorrelationId, agent.Length == 0 ? null : agent);
    }

    private static void Anonymous(RouteHandlerBuilder endpoint) =>
        endpoint.AllowAnonymous().WithMetadata(new PlatformEndpointMetadata("anonymous", null));

    private static void Signed(RouteHandlerBuilder endpoint, string kind, string? permission) =>
        endpoint.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = Scheme }).WithMetadata(new PlatformEndpointMetadata(kind, permission));

    /// <summary>The platform session is checked again on every request, then the permission; a refusal is audited.</summary>
    private static async Task<IResult> AsCallerAsync(HttpContext http, string? permission, string action, Func<PlatformCaller, Task<IResult>> run, CancellationToken ct)
    {
        if (http.User.FindFirstValue(PlatformClaims.Platform) != "1"
            || !Guid.TryParse(http.User.FindFirstValue("sub"), out var userId) || !Guid.TryParse(http.User.FindFirstValue("sid"), out var sessionId))
        {
            return Problem(StatusCodes.Status401Unauthorized, PlatformErrors.SessionEnded);
        }

        var signIn = http.RequestServices.GetService(typeof(IPlatformSignIn)) as IPlatformSignIn ?? throw new InvalidOperationException("Platform sign-in is not registered.");
        if (await signIn.CheckSessionAsync(userId, sessionId, Request(http), ct).ConfigureAwait(false) is not { } caller)
        {
            return Problem(StatusCodes.Status401Unauthorized, PlatformErrors.SessionEnded);
        }

        if (permission is not null && !PlatformRoles.Allows(caller.Role, permission))
        {
            var users = (IPlatformUsers)http.RequestServices.GetService(typeof(IPlatformUsers))!;
            await users.RecordRefusalAsync(caller, action, permission, Request(http), ct).ConfigureAwait(false);
            return Problem(StatusCodes.Status403Forbidden, PlatformErrors.Forbidden);
        }

        return await run(caller).ConfigureAwait(false);
    }

    private static IResult Answer(PlatformAuthResult result, HttpContext http)
    {
        switch (result.Outcome)
        {
            case PlatformAuthOutcome.MfaRequired:
                return Results.Ok(new PlatformAuthResponse("mfa_required", ChallengeToken: result.ChallengeToken));
            case PlatformAuthOutcome.Invalid:
                return Problem(StatusCodes.Status400BadRequest, PlatformErrors.InvalidRequest, result.Errors);
            case PlatformAuthOutcome.Tokens when result.Tokens is { } t:
                var browser = IsBrowser(http);
                if (browser)
                {
                    http.Response.Cookies.Append(RefreshCookie, t.RefreshToken, CookieOptions());
                }

                return Results.Ok(new PlatformAuthResponse("tokens", t.AccessToken, t.AccessTokenExpiresAt, browser ? null : t.RefreshToken, t.SessionId, IdleTimeoutMinutes: PlatformSignInPolicy.IdleMinutes));
            default:
                if (IsBrowser(http))
                {
                    http.Response.Cookies.Delete(RefreshCookie, CookieOptions());
                }

                return Failed();
        }
    }

    private static IResult UserResult(PlatformAdminResult result, HttpContext http) =>
        result.Done ? Results.Ok(new PlatformUserResponse(result.User!, Link(http, result.Activation))) : Refusal(result);

    private static IResult Refusal(PlatformAdminResult result) =>
        result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(result.Error is PlatformErrors.LastAdmin or PlatformErrors.Self or PlatformErrors.EmailTaken ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest, result.Error ?? PlatformErrors.InvalidRequest);

    /// <summary>The activation link on the platform host this request came to (routing allows no other host here).</summary>
    private static PlatformActivationLink? Link(HttpContext http, PlatformActivation? activation) =>
        activation is null ? null : new PlatformActivationLink($"https://{http.Request.Host.Host}/activate?token={Uri.EscapeDataString(activation.Token)}", activation.ExpiresAt);

    private static IResult Failed() => Problem(StatusCodes.Status401Unauthorized, PlatformErrors.SignInFailed);

    private static IResult Problem(int status, string title, IReadOnlyList<string>? errors = null) =>
        Results.Problem(statusCode: status, title: title, extensions: errors is null ? null : new Dictionary<string, object?> { ["errors"] = errors });

    private static bool IsBrowser(HttpContext http) =>
        http.Request.Headers.TryGetValue("X-Erp-Client", out var value) && value.Count == 1 && string.Equals(value[0], "web", StringComparison.Ordinal);

    private static string? Cookie(HttpContext http) => http.Request.Cookies.TryGetValue(RefreshCookie, out var token) ? token : null;

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = CookiePath,
        IsEssential = true,
    };

    private static bool TryInstant(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }
}
