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

/// <summary>S1.63b (Build item 9): <c>Environment</c> is the installation's own kind from host setting <c>Platform:Environment</c> (production unless set), for the console's banner.</summary>
public sealed record PlatformMeResponse(Guid Id, string Email, string DisplayName, string Role, IReadOnlyList<string> Permissions, int IdleTimeoutMinutes, string Environment);

/// <summary>
/// A platform user's answer: the person, whether the activation link was e-mailed to them (it is never shown; S1.17a review finding 4), or the
/// request that holds the change for a second admin (<c>User</c> is then empty).
/// </summary>
public sealed record PlatformUserResponse(PlatformUserRow? User, bool? LinkSent, Guid? RequestId);

public sealed record PlatformViewBody(string? Name, System.Text.Json.JsonElement Filters);

public sealed record PlatformLegalHoldBody(bool Hold, string? Reason);

public sealed record PlatformDecisionBody(string? Note);

public sealed record PlatformApplyBody(string? SignedEntitlement);

/// <summary>
/// Endpoints of the vendor platform console (slice S1.17a; FR-ADM-PLT-10; rulings Q1 to Q4), under <c>/api/platform</c>.
/// They answer only on the platform host names (tenant resolution refuses them elsewhere) and only to platform tokens
/// (scheme <see cref="Scheme"/>: the console's own key and audience). Every authenticated request checks the platform session
/// again (idle 15 minutes, absolute 8 hours, person active) and the role's permission; refusals are audited. Error titles are
/// localization keys. Nothing here reads a customer's database.
/// </summary>
public static partial class PlatformEndpoints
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
            Answer(await s.RefreshAsync(IsBrowser(http) ? Cookie(http) : body.RefreshToken, Request(http), ct).ConfigureAwait(false), http)).WithMetadata(new UncountedSignInMetadata()));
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
            Task.FromResult(Results.Ok(new PlatformMeResponse(caller.UserId, caller.Email, caller.DisplayName, caller.Role, PlatformRoles.PermissionsOf(caller.Role), PlatformSignInPolicy.IdleMinutes,
                ConsoleEnvironment(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(http.RequestServices)["Platform:Environment"])))))),
            "self", null);

        const string Manage = PlatformPermissions.UsersManage;
        Signed(api.MapGet("/users", (IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.list", ct: ct, run: async caller =>
            Results.Ok(await s.ListAsync(caller, Request(http), ct).ConfigureAwait(false)))), "action", Manage);
        Signed(api.MapPost("/users", (PlatformUserCreateRequest body, IPlatformUsers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.users.create", ct: ct, run: async caller =>
        {
            var result = await s.CreateAsync(caller, body.Email, body.DisplayName, body.Role, Request(http), ct).ConfigureAwait(false);
            return result.Done ? (result.RequestId is not null ? Results.Accepted(null, new PlatformUserResponse(null, null, result.RequestId))
                : Results.Created($"/api/platform/users/{result.User!.Id}", new PlatformUserResponse(result.User, result.LinkSent, null))) : Refusal(result);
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
        MapCustomerEndpoints(api);
        MapRequestEndpoints(api);
        MapFleetEndpoints(api);
        MapEnvironmentEndpoints(api); // S1.63b
        MapSupportEndpoints(api); // S1.63b
        MapPushRelayEndpoints(api); // S1.77a
        MapOffboardingEndpoints(api); // G19
        return app;
    }

    // ------------------------------------------------------------------ customers (slice S1.17b)

    private static void MapCustomerEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.TenantsRead;
        const string Provision = PlatformPermissions.TenantsProvision;
        const string Lifecycle = PlatformPermissions.TenantsLifecycle;
        const string Backups = PlatformPermissions.Backups;
        const string Licensing = PlatformPermissions.EntitlementsManage;

        Signed(api.MapGet("/customers", (string? q, string? status, string? region, string? cluster, string? edition, string? module, string? licence, string? health, string? sort, bool? desc, int? offset, int? limit,
            IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.list", ct: ct, run: async caller =>
            Results.Ok(await s.ListAsync(caller, new PlatformCustomerQuery(q, status, region, cluster, edition, module, licence, health, sort, desc ?? false, offset ?? 0, limit ?? 50), Request(http), ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/customers/export", (string? q, string? status, string? region, string? cluster, string? edition, string? module, string? licence, string? health, string? sort, bool? desc,
            IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.export", ct: ct, run: async caller =>
            Results.Text(await s.ExportCsvAsync(caller, new PlatformCustomerQuery(q, status, region, cluster, edition, module, licence, health, sort, desc ?? false, 0, int.MaxValue), Request(http), ct).ConfigureAwait(false), "text/csv", System.Text.Encoding.UTF8))), "action", Read);
        Signed(api.MapGet("/customers/{code}", (string code, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.view", ct: ct, run: async caller =>
            await s.GetAsync(caller, code, Request(http), ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapGet("/customers/{code}/entitlements", (string code, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.entitlements", ct: ct, run: async caller =>
            Results.Ok(await s.EntitlementsAsync(caller, code, ct).ConfigureAwait(false)))), "action", Read);
        // S1.74b (FR-ADM-PLT-04, R-1511): the licences the vendor issued and recorded, with revocation; never a key or signature value.
        Signed(api.MapGet("/licences", (string? customer, string? status, int? limit, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.licences.list", ct: ct, run: async caller =>
            Results.Ok(await s.LicencesAsync(caller, customer, status, limit ?? 100, ct).ConfigureAwait(false)))), "action", Read);
        // S1.74b (FR-ADM-PLT-06 and -08, R-1512, R-1513): the pack catalogue with the customers on each version, and capacity, slow tenants, backlogs, alerts and move planning,
        // from the figures the tenant report recorded (counts and sizes only).
        Signed(api.MapGet("/packs", (string? packId, IPlatformCapacity s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.packs.list", ct: ct, run: async caller =>
            Results.Ok(await s.PacksAsync(caller, packId, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/capacity", (int? slowMinutes, int? top, IPlatformCapacity s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.capacity.view", ct: ct, run: async caller =>
            Results.Ok(await s.CapacityAsync(caller, slowMinutes ?? 15, top ?? 0, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapPost("/capacity/refresh", (string? customer, IPlatformCapacity s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.capacity.refresh", ct: ct, run: async caller =>
            Results.Ok(await s.RefreshAsync(caller, customer, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/customers/{code}/backups", (string code, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.backups", ct: ct, run: async caller =>
            Results.Ok(await s.BackupsAsync(caller, code, ct).ConfigureAwait(false)))), "action", Read);
        // S1.74a-r1 (FR-KRN-TEN-06, R-1252): the customer's moves; a move itself is the operator's command (tenant move-request, tenant move).
        Signed(api.MapGet("/customers/{code}/moves", (string code, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customers.moves", ct: ct, run: async caller =>
            Results.Ok(await s.MovesAsync(caller, code, ct).ConfigureAwait(false)))), "action", Read);

        Signed(api.MapGet("/customer-views", (IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customer_views.list", ct: ct, run: async caller =>
            Results.Ok(await s.ViewsAsync(caller, ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapPost("/customer-views", (PlatformViewBody body, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customer_views.save", ct: ct, run: async caller =>
            await s.SaveViewAsync(caller, body.Name, body.Filters, Request(http), ct).ConfigureAwait(false) is { } view ? Results.Ok(view) : Problem(StatusCodes.Status400BadRequest, PlatformErrors.ViewInvalid))), "action", Read);
        Signed(api.MapDelete("/customer-views/{id:guid}", (Guid id, IPlatformCustomers s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.customer_views.delete", ct: ct, run: async caller =>
            await s.DeleteViewAsync(caller, id, ct).ConfigureAwait(false) ? Results.NoContent() : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);

        // The wizard (FR-ADM-PLT-02): clusters, edition drafts, start (the same call retries), progress and the smoke test.
        Signed(api.MapGet("/clusters", (IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Provision, "platform.clusters.list", ct: ct, run: async caller =>
            Results.Ok(await s.ClustersAsync(caller, ct).ConfigureAwait(false)))), "action", Provision);
        Signed(api.MapGet("/edition-drafts", (string? code, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Provision, "platform.edition_drafts", ct: ct, run: async caller =>
            Results.Ok(await s.EditionDraftsAsync(caller, code, ct).ConfigureAwait(false)))), "action", Provision);
        Signed(api.MapPost("/customers", (PlatformProvisionRequest body, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Provision, "platform.provision.start", ct: ct, run: async caller =>
            OperationResult(await s.StartProvisioningAsync(caller, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Provision);
        Signed(api.MapGet("/customers/{code}/provisioning", (string code, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Provision, "platform.provision.state", ct: ct, run: async caller =>
            await s.ProvisioningStateAsync(caller, code, ct).ConfigureAwait(false) is { } state ? Results.Ok(state) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Provision);
        Signed(api.MapPost("/customers/{code}/smoke-test", (string code, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Provision, "platform.smoke_test", ct: ct, run: async caller =>
            await s.SmokeTestAsync(caller, code, Request(http), ct).ConfigureAwait(false) is { } result ? Results.Ok(result) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Provision);

        // Lifecycle (FR-ADM-PLT-11): suspend and resume are asked for and approved by another person; legal hold is a platform admin's; backup now.
        Signed(api.MapPost("/customers/{code}/suspend-request", (string code, PlatformReasonRequest body, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.request.ask", ct: ct, run: async caller =>
            RequestResult(await s.AskLifecycleAsync(caller, PlatformRequestKinds.TenantSuspend, code, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/resume-request", (string code, PlatformReasonRequest body, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.request.ask", ct: ct, run: async caller =>
            RequestResult(await s.AskLifecycleAsync(caller, PlatformRequestKinds.TenantResume, code, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/legal-hold", (string code, PlatformLegalHoldBody body, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, PlatformPermissions.TenantsLegalHold, "platform.legal_hold", ct: ct, run: async caller =>
            OperationResult(await s.SetLegalHoldAsync(caller, code, body.Hold, body.Reason, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", PlatformPermissions.TenantsLegalHold);
        Signed(api.MapPost("/customers/{code}/backup", (string code, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Backups, "platform.backup.start", ct: ct, run: async caller =>
            OperationResult(await s.StartBackupAsync(caller, code, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Backups);
        Signed(api.MapGet("/customers/{code}/backup", (string code, IPlatformOperations s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Backups, "platform.backup.state", ct: ct, run: async caller =>
            await s.BackupStateAsync(caller, code, ct).ConfigureAwait(false) is { } state ? Results.Ok(state) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Backups);

        // Entitlement changes (FR-ADM-PLT-03): preview the difference, then ask; the request is decided on the requests page.
        Signed(api.MapPost("/customers/{code}/entitlement-changes/preview", (string code, PlatformEntitlementChange body, IPlatformEntitlements s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Licensing, "platform.entitlements.preview", ct: ct, run: async caller =>
            DraftResult(await s.PreviewAsync(caller, body with { Code = code }, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Licensing);
        Signed(api.MapPost("/customers/{code}/entitlement-changes", (string code, PlatformEntitlementChange body, IPlatformEntitlements s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Licensing, "platform.entitlements.ask", ct: ct, run: async caller =>
            DraftResult(await s.AskAsync(caller, body with { Code = code }, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Licensing);
    }

    private static void MapRequestEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.TenantsRead;
        const string Approve = PlatformPermissions.Approve;
        Signed(api.MapGet("/requests", (string? view, string? tenant, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.requests.list", ct: ct, run: async caller =>
            Results.Ok(await s.ListAsync(caller, view, tenant, Request(http), ct).ConfigureAwait(false)))), "action", Read);
        Signed(api.MapGet("/requests/{id:guid}", (Guid id, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.requests.view", ct: ct, run: async caller =>
            await s.GetAsync(caller, id, Request(http), ct).ConfigureAwait(false) is { } row ? Results.Ok(row) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapPost("/requests/{id:guid}/approve", (Guid id, PlatformDecisionBody body, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Approve, "platform.request.approve", ct: ct, run: async caller =>
            RequestResult(await s.ApproveAsync(caller, id, body.Note, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Approve);
        Signed(api.MapPost("/requests/{id:guid}/reject", (Guid id, PlatformDecisionBody body, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Approve, "platform.request.reject", ct: ct, run: async caller =>
            RequestResult(await s.RejectAsync(caller, id, body.Note, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Approve);
        Signed(api.MapPost("/requests/{id:guid}/withdraw", (Guid id, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.request.withdraw", ct: ct, run: async caller =>
            RequestResult(await s.WithdrawAsync(caller, id, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Read);
        Signed(api.MapPost("/requests/{id:guid}/apply", (Guid id, PlatformApplyBody body, IPlatformRequests s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.request.apply", ct: ct, run: async caller =>
            RequestResult(await s.ApplyAsync(caller, id, body.SignedEntitlement, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Read);
    }

    private static IResult RequestResult(PlatformRequestResult result, int okStatus) =>
        result.Done ? Results.Json(result.Request, statusCode: okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(ErrorStatus(result.Error), result.Error ?? PlatformErrors.InvalidRequest, null, result.Request);

    private static IResult OperationResult(PlatformOperationResult result, int okStatus) =>
        result.Done ? Results.Json(result.State is null ? new { } : (object)result.State, statusCode: okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(ErrorStatus(result.Error), result.Error ?? PlatformErrors.InvalidRequest, result.Errors);

    private static IResult DraftResult(PlatformEntitlementDraftResult result, int okStatus) =>
        result.Done ? Results.Json(result, statusCode: okStatus) : Problem(ErrorStatus(result.Error), result.Error ?? PlatformErrors.InvalidRequest, result.Errors);

    /// <summary>Refusals that conflict with the state of things are 409; a person who may not decide is 403; everything else the caller can fix is 400.</summary>
    private static int ErrorStatus(string? error) => error switch
    {
        PlatformErrors.Forbidden or PlatformRequestErrors.OwnRequest or PlatformRequestErrors.MayNotApprove or PlatformRequestErrors.AskerMadeApprover => StatusCodes.Status403Forbidden,
        PlatformErrors.TenantState or PlatformErrors.BackupBusy or PlatformErrors.EnvironmentBusy or PlatformRequestErrors.NotPending or PlatformRequestErrors.Expired or PlatformRequestErrors.AlreadyOpen or PlatformRequestErrors.NotApproved => StatusCodes.Status409Conflict,
        // G19: what the state of the customer refuses is a conflict; what the caller typed is a bad request.
        OffboardingErrors.AtTheCustomers or OffboardingErrors.NoDatabase or OffboardingErrors.NotClosed or OffboardingErrors.Begun or OffboardingErrors.KeepNotSet or OffboardingErrors.TooEarly or OffboardingErrors.LegalHold
            or OffboardingErrors.CopyMissing or OffboardingErrors.HoldsNotCounted or OffboardingErrors.MoreHolds or OffboardingErrors.Busy or OffboardingErrors.NoApproval or OffboardingErrors.StatementChanged
            or OffboardingErrors.OutsideNotYet => StatusCodes.Status409Conflict,
        OffboardingErrors.NotConfigured => StatusCodes.Status503ServiceUnavailable,
        PlatformErrors.BackupNotConfigured => StatusCodes.Status503ServiceUnavailable,
        PlatformErrors.TenantUnknown => StatusCodes.Status404NotFound,
        _ => StatusCodes.Status400BadRequest,
    };


    /// <summary>The caller's address, the request's correlation id (S1.07 middleware) and browser, for the platform audit.</summary>
    public static PlatformRequestInfo Request(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var info = AuditCorrelation.Of(http);
        var agent = http.Request.Headers.UserAgent.ToString();
        return new PlatformRequestInfo(info?.IpAddress ?? http.Connection.RemoteIpAddress?.ToString(), info?.CorrelationId, agent.Length == 0 ? null : agent, http.Request.Host.Host);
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
        !result.Done ? Refusal(result)
        : result.RequestId is not null ? Results.Accepted(null, new PlatformUserResponse(null, null, result.RequestId))
        : Results.Ok(new PlatformUserResponse(result.User, result.LinkSent, null));

    private static IResult Refusal(PlatformAdminResult result) =>
        result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(result.Error is PlatformErrors.LastAdmin or PlatformErrors.Self or PlatformErrors.EmailTaken ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest, result.Error ?? PlatformErrors.InvalidRequest);

    private static IResult Failed() => Problem(StatusCodes.Status401Unauthorized, PlatformErrors.SignInFailed);

    /// <summary>The console's own environment word: <c>production</c> unless the host setting names <c>uat</c> or <c>sandbox</c> (anything else is shown as UAT: never production by mistake).</summary>
    internal static string ConsoleEnvironment(string? configured) =>
        string.IsNullOrWhiteSpace(configured) || configured.Trim().Equals("production", StringComparison.OrdinalIgnoreCase) ? "production"
        : configured.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase) ? "sandbox" : "uat";

    private static IResult Problem(int status, string title, IReadOnlyList<string>? errors = null, PlatformRequestRow? request = null) =>
        Results.Problem(statusCode: status, title: title, extensions: errors is null && request is null ? null
            : new Dictionary<string, object?> { ["errors"] = errors, ["request"] = request });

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
