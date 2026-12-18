using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The probe of the vendor platform console's endpoints (slice S1.17a, ruling Q1): no platform endpoint is reachable on a
/// customer's host (404 with no body, exactly like a path that does not exist), with or without a token; on the console host a
/// customer token and no token are refused (401) for every endpoint that needs a sign-in, and a sign-in step given a customer's
/// credentials fails; no answer carries the platform person's data on a customer host; and neither customer's database changes.
/// Positive control: the same endpoint answers a signed-in platform admin on the console host.
/// </summary>
public sealed class PlatformProbe(IsolationFixture fx, WebApplication app)
{
    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        // S1.17b: the positive control signs in as a person whose role holds the endpoint's permission (provisioning, licensing and support have their own endpoints).
        var role = endpoint.PlatformPermission is { } needed ? PlatformRoles.All.First(r => PlatformRoles.Allows(r, needed)) : PlatformRoles.PlatformAdmin;
        var (adminId, email, adminToken) = await AdminAsync(ct, role);
        var path = endpoint.Pattern.Replace("{id:guid}", adminId.ToString(), StringComparison.Ordinal);
        var body = Body(endpoint);
        var method = new HttpMethod(endpoint.Method);
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var beforeA = await fx.FingerprintAsync(fx.CodeA, ct);
        var beforeB = await fx.FingerprintAsync(fx.CodeB, ct);

        foreach (var (label, host, token) in new (string, string, string?)[]
        {
            ("A host + A token", fx.HostA, tokenA),
            ("A host + platform token", fx.HostA, adminToken),
            ("B host + no token", fx.HostB, null),
        })
        {
            var reply = await SendAsync(host, token, method, path, body, ct);
            if (reply.Status != HttpStatusCode.NotFound || reply.Body.Length != 0)
            {
                failures.Add($"{endpoint} [{label}]: expected 404 with no body (a path that does not exist), got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var console = TenancyFixture.ConsoleHost;
        if (endpoint.Kind == EndpointKind.PlatformPublic)
        {
            // S1.65b (R-850): the company-code lookup gives each customer's own host name and nothing else, whatever token is sent; an unknown code and a
            // malformed one get the same fixed answer; nothing of A's is read through it (the database fingerprints below).
            foreach (var (label, token, code, expected) in new (string, string?, string, string?)[]
            {
                ("console host + no token, A's code", null, fx.CodeA, fx.HostA),
                ("console host + A token, B's code", tokenA, fx.CodeB, fx.HostB),
                ("console host + A token, unknown code", tokenA, "zz" + fx.CodeA + "unknown", null),
            })
            {
                var reply = await SendAsync(console, token, method, path + "?code=" + Uri.EscapeDataString(code), null, ct);
                var wanted = expected is null ? Erp.Kernel.Api.Platform.TenantEndpointEndpoints.NotFoundBody
                    : JsonSerializer.Serialize(new { host = expected });
                if (reply.Status != (expected is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) || reply.Body != wanted)
                {
                    failures.Add($"{endpoint} [{label}]: expected {(expected is null ? "the fixed not-found answer" : "only the customer's host")}, got {(int)reply.Status}. {Short(reply.Body)}");
                }
            }
        }
        else if (endpoint.Kind == EndpointKind.PlatformRelay)
        {
            // S1.77a (R-770): the relay takes no customer from a token or a body; A's token, no token and a body naming A all meet the relay's own refusal (no
            // signature, or no relay on this host), never an answer, and nothing of A's is read or changed (the fingerprints below).
            foreach (var (label, token) in new (string, string?)[] { ("console host + A token", tokenA), ("console host + no token", null) })
            {
                var reply = await SendAsync(console, token, method, path, new { licence = fx.CodeA, tenant = fx.CodeA, notificationId = Guid.CreateVersion7(), token = "probe", titleKey = "notifications.push.x", link = "/", language = "en" }, ct);
                var refused = reply.Status is HttpStatusCode.Unauthorized or HttpStatusCode.ServiceUnavailable
                    && (reply.Body.Contains("\"errors.push_relay.", StringComparison.Ordinal) || reply.Body.Contains("\"errors.licence_service.", StringComparison.Ordinal)); // S1.74a2
                if (!refused)
                {
                    failures.Add($"{endpoint} [{label}]: expected the relay's own refusal (401 or 503 errors.push_relay.* or errors.licence_service.*), got {(int)reply.Status}. {Short(reply.Body)}");
                }
            }
        }
        else if (endpoint.Kind == EndpointKind.PlatformAnonymous)
        {
            // A sign-in step given a customer's token and a customer administrator's login: never a platform session.
            var reply = await SendAsync(console, tokenA, method, path, new { email = "admin@" + fx.CodeA + ".example.test", password = "x", token = tokenA, refreshToken = tokenA, challengeToken = tokenA, code = "000000" }, ct);
            if ((int)reply.Status is >= 200 and < 300 or >= 500)
            {
                failures.Add($"{endpoint} [console host + customer token and login]: expected a refusal, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }
        else
        {
            foreach (var (label, token) in new (string, string?)[] { ("console host + A token", tokenA), ("console host + no token", null) })
            {
                var reply = await SendAsync(console, token, method, path, body, ct);
                if (reply.Status != HttpStatusCode.Unauthorized)
                {
                    failures.Add($"{endpoint} [{label}]: expected 401, got {(int)reply.Status}. {Short(reply.Body)}");
                }
            }

            // Positive control: the platform admin on the console host is served (an unknown or own id answers the platform's own refusal).
            var own = await SendAsync(console, adminToken, method, path, body, ct);
            if (own.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)own.Status >= 500 || (own.Status == HttpStatusCode.NotFound && own.Body.Length == 0))
            {
                failures.Add($"{endpoint}: positive control failed: the platform admin on the console host got {(int)own.Status}. {Short(own.Body)}");
            }
        }

        foreach (var (code, before) in new[] { (fx.CodeA, beforeA), (fx.CodeB, beforeB) })
        {
            var after = await fx.FingerprintAsync(code, ct);
            var changed = before.Where(kv => !after.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => kv.Key).ToList();
            if (changed.Count > 0)
            {
                failures.Add($"{endpoint}: customer {code}'s database changed: {string.Join(", ", changed)}");
            }
        }

        _ = email;
        return failures;
    }

    private static readonly SemaphoreSlim ConsoleTokenGate = new(1, 1);
    private static (string Suffix, string Token, DateTimeOffset At)? consoleToken;

    /// <summary>
    /// S1.17a review finding 8: a platform admin's console token sent to a customer endpoint on customer A's own host must be refused
    /// (401) or meet a path that does not exist for A (404), never answered. Anonymous endpoints ignore tokens and are left out. The
    /// token is made once and renewed before its 5 minutes run out, so a refusal is never just an expired token.
    /// </summary>
    public async Task<IReadOnlyList<string>> CustomerEndpointRefusesConsoleTokenAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Anonymous)
        {
            return [];
        }

        var token = await ConsoleTokenAsync(ct);
        var path = endpoint.Pattern;
        while (path.IndexOf('{', StringComparison.Ordinal) is var open and >= 0)
        {
            path = path[..open] + Guid.Empty + path[(path.IndexOf('}', open) + 1)..];
        }

        var method = new HttpMethod(endpoint.Method == "*" ? "GET" : endpoint.Method);
        var reply = await SendAsync(fx.HostA, token, method, path, endpoint.Method is "GET" or "*" ? null : new { }, ct);
        if (reply.Status == HttpStatusCode.UnsupportedMediaType)
        {
            // An endpoint that takes only a form (file uploads): routing refused the JSON before the token was looked at, so send a form.
            reply = await SendFormAsync(fx.HostA, token, method, path, ct);
        }

        return reply.Status is HttpStatusCode.Unauthorized || (reply.Status == HttpStatusCode.NotFound && reply.Body.Length == 0)
            ? []
            : [$"{endpoint} [A host + platform console token]: expected 401, got {(int)reply.Status}. {Short(reply.Body)}"];
    }

    private async Task<string> ConsoleTokenAsync(CancellationToken ct)
    {
        await ConsoleTokenGate.WaitAsync(ct);
        try
        {
            if (consoleToken is { } cached && cached.Suffix == fx.Tenancy.Suffix && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(3))
            {
                return cached.Token;
            }

            var (_, _, token) = await AdminAsync(ct);
            var me = await SendAsync(TenancyFixture.ConsoleHost, token, HttpMethod.Get, "/api/platform/me", null, ct);
            Assert.True(me.Status == HttpStatusCode.OK, "the console token of the isolation suite must be valid on the console: " + me.Body); // positive control
            consoleToken = (fx.Tenancy.Suffix, token, DateTimeOffset.UtcNow);
            return token;
        }
        finally
        {
            ConsoleTokenGate.Release();
        }
    }

    /// <summary>A body every platform endpoint accepts in shape (unknown fields are ignored).</summary>
    private static object? Body(ApiEndpoint endpoint) =>
        endpoint.Method == "GET" ? null : new { reason = "isolation probe", role = "support", status = "active", email = "x@probe.test", displayName = "Probe" };

    /// <summary>A platform admin of this probe, activated through the console the way production does it, and the access token of that session.</summary>
    private async Task<(Guid Id, string Email, string Token)> AdminAsync(CancellationToken ct, string role = PlatformRoles.PlatformAdmin)
    {
        var email = "probe-" + Guid.NewGuid().ToString("N")[..10] + "@vendor.test";
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);
        var token = OpaqueTokens.New();
        await using (var cp = new NpgsqlConnection(fx.Tenancy.Options.ConnectionString))
        {
            await cp.OpenAsync(ct);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'Probe', $4, false, 'active', $3, $1, $3, $1)
                """, ct, id, email, now, role);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_tokens (id, platform_user_id, purpose, token_hash, expires_at, used_at, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'activation', $3, $4, null, $5, $2, $5, $2)
                """, ct, Guid.CreateVersion7(now), id, OpaqueTokens.Hash(token), now.AddHours(1), now);
        }

        var start = await SendAsync(TenancyFixture.ConsoleHost, null, HttpMethod.Post, "/api/platform/auth/activation", new { token }, ct);
        using var started = JsonDocument.Parse(start.Body);
        var secret = Base32.Decode(started.RootElement.GetProperty("secret").GetString()!);
        var done = await SendAsync(TenancyFixture.ConsoleHost, null, HttpMethod.Post, "/api/platform/auth/activation/complete", new
        {
            token,
            newPassword = "Probe-Password-2026!",
            deviceId = started.RootElement.GetProperty("deviceId").GetGuid(),
            code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)),
        }, ct);
        using var tokens = JsonDocument.Parse(done.Body);
        return (id, email, tokens.RootElement.GetProperty("accessToken").GetString()!);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string host, string? token, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://" + host);
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<(HttpStatusCode Status, string Body)> SendFormAsync(string host, string token, HttpMethod method, string path, CancellationToken ct)
    {
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://" + host);
        using var form = new MultipartFormDataContent { { new StringContent("probe"), "note" } };
        using var request = new HttpRequestMessage(method, path) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";
}
