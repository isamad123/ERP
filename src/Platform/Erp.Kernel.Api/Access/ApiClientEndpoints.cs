using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Access;

/// <summary>
/// The API client endpoints (slice S1.27c Build item 10, FR-ADM-SEC-02), under <c>/api/iam/api-clients</c>: scope options, create (the secret is in the answer once,
/// never cached), list, read, rotate, revoke and usage. They are for people with <see cref="ApiClientPermissions.Manage"/> or <see cref="ApiClientPermissions.Read"/>;
/// an API key can never reach them (the key gate refuses everything under <c>/api/iam</c>). The customer comes from the host, never from the request.
/// </summary>
public static class ApiClientEndpoints
{
    private const string Resource = "iam.api_clients";

    /// <summary>The token endpoint: <c>grant_type=client_credentials</c>, the client's id and secret, an optional space-separated <c>scope</c> that can only narrow.</summary>
    private static async Task<IResult> TokenAsync(HttpContext http, IApiClientTokens tokens, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!http.Request.HasFormContentType)
        {
            return OAuthError("invalid_request", StatusCodes.Status400BadRequest);
        }

        var form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false);
        if (!string.Equals(form["grant_type"].ToString(), "client_credentials", StringComparison.Ordinal))
        {
            return OAuthError("unsupported_grant_type", StatusCodes.Status400BadRequest);
        }

        string? clientId = form["client_id"].ToString();
        string? secret = form["client_secret"].ToString();
        var authorization = http.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var pair = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim()));
                var colon = pair.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    clientId = Uri.UnescapeDataString(pair[..colon]);
                    secret = Uri.UnescapeDataString(pair[(colon + 1)..]);
                }
            }
            catch (FormatException)
            {
                return OAuthError("invalid_client", StatusCodes.Status401Unauthorized, basic: true);
            }
        }

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(secret))
        {
            return OAuthError("invalid_client", StatusCodes.Status401Unauthorized, basic: true);
        }

        var scope = form["scope"].ToString();
        var requested = string.IsNullOrWhiteSpace(scope) ? null : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var token = await tokens.IssueAsync(clientId, secret, requested, http.Connection.RemoteIpAddress?.ToString(), ct).ConfigureAwait(false);
        return token.Error switch
        {
            null => Results.Json(new Dictionary<string, object>
            {
                ["access_token"] = token.AccessToken!,
                ["token_type"] = "Bearer",
                ["expires_in"] = token.ExpiresInSeconds,
                ["scope"] = string.Join(' ', token.Scopes),
            }),
            "invalid_scope" => OAuthError("invalid_scope", StatusCodes.Status400BadRequest),
            // Review S1.74a1 L1: the key check is busy (too many secret checks at once), not a wrong client: try again shortly.
            _ when token.Failure == ApiKeyFailure.Busy => Busy(http),
            _ when token.Failure == ApiKeyFailure.IpNotAllowed => OAuthError("invalid_client", StatusCodes.Status403Forbidden),
            _ => OAuthError("invalid_client", StatusCodes.Status401Unauthorized, basic: true),
        };
    }

    private static IResult Busy(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "5";
        return OAuthError("temporarily_unavailable", StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult OAuthError(string error, int status, bool basic = false) =>
        Results.Json(new Dictionary<string, string> { ["error"] = error }, statusCode: status, contentType: basic ? "application/json; charset=utf-8" : null);

    public static IEndpointRouteBuilder MapApiClientEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/iam/api-clients").WithTags(Resource);

        // S1.74a (FR-KRN-IAM-05, R-1261): the OAuth client-credentials grant (RFC 6749 section 4.4). Anonymous: the client authenticates with its id and secret
        // (HTTP Basic or the form); the customer comes from the host; the answer is never cached.
        app.MapPost(ApiClientCodes.TokenPath, TokenAsync).AllowAnonymous().WithTags(Resource)
            .WithMetadata(new IdentityEndpointMetadata("anonymous", null, AllowedWhenReadOnly: true));

        Tag(g.MapGet("/scope-options", (IApiClientService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ScopeOptionsAsync(ct).ConfigureAwait(false)))), "catalog", ApiClientPermissions.Read);
        Tag(g.MapGet("/", (IApiClientService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)))), "catalog", ApiClientPermissions.Read);
        Wide(g.MapPost("/", (ApiClientCreateRequest body, HttpContext http, IApiClientService s, CancellationToken ct) => RunAsync(async () =>
        {
            var secret = await s.CreateAsync(body, ct).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(secret, statusCode: StatusCodes.Status201Created);
        })), "create", ApiClientPermissions.Manage);
        Tag(g.MapGet("/{id:guid}", (Guid id, IApiClientService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action", ApiClientPermissions.Read);
        Wide(g.MapPost("/{id:guid}/rotate", (Guid id, HttpContext http, IApiClientService s, CancellationToken ct) => RunAsync(async () =>
        {
            var secret = await s.RotateAsync(id, ct).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(secret);
        })), "record_action", ApiClientPermissions.Manage);
        Wide(g.MapPost("/{id:guid}/revoke", (Guid id, IApiClientService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.RevokeAsync(id, ct).ConfigureAwait(false)))), "record_action", ApiClientPermissions.Manage);
        Tag(g.MapGet("/{id:guid}/usage", (Guid id, [FromQuery] int? days, IApiClientService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.UsageAsync(id, days ?? 30, ct).ConfigureAwait(false)))), "record_action", ApiClientPermissions.Read);
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ApiClientException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, permission));
}
