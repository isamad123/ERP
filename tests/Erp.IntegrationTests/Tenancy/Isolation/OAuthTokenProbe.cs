using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the OAuth client-credentials token endpoint (slice S1.74a, FR-KRN-IAM-05, R-1261). Each customer gets an API client made
/// through its own API (the secret is shown once). A's client id and secret sent to B's host (HTTP Basic or the form, with and without headers naming
/// A) are refused 401 and nothing of A's comes back; an unknown host answers 404; A's database is unchanged; A gets a token on its own host, and that
/// token is refused (401) on B's host.
/// </summary>
public sealed class OAuthTokenProbe(IsolationFixture fx, WebApplication app)
{
    private const string Caller = "203.0.113.7";

    private static readonly string[] Scopes = ["hrm.attendance_devices.push"];

    private static readonly string[] Callers = [Caller];

    private sealed record Material(Guid Client, string ClientId, string Secret, string Name);

    public static bool Covers(string pattern) => pattern.StartsWith("/api/iam/oauth/", StringComparison.Ordinal);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Key != "POST /api/iam/oauth/token")
        {
            throw new InvalidOperationException($"No probe for OAuth endpoint {endpoint}; extend OAuthTokenProbe.");
        }

        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, fx.HostA, ct);
        _ = await MaterialAsync(fx.CodeB, fx.HostB, ct);
        var markers = new[] { a.Client.ToString(), a.ClientId, a.Name };
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var basic in new[] { true, false })
        {
            foreach (var hints in new[] { false, true })
            {
                var label = (basic ? "Basic" : "form") + (hints ? ", B host + headers/query naming A" : ", B host");
                var reply = await TokenAsync(fx.HostB, a, basic, hints, ct);
                if (reply.Status != HttpStatusCode.Unauthorized)
                {
                    failures.Add($"{endpoint} [{label}]: expected 401 for A's client on B's host, got {(int)reply.Status}. {Short(reply.Body)}");
                }

                var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
                if (leaked.Count > 0)
                {
                    failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's data {string.Join(", ", leaked)}. {Short(reply.Body)}");
                }
            }
        }

        var unknown = await TokenAsync("unknown-" + fx.Tenancy.Suffix + ".erp.test", a, basic: true, hints: false, ct);
        if (unknown.Status != HttpStatusCode.NotFound)
        {
            failures.Add($"{endpoint} [unknown host]: expected 404, got {(int)unknown.Status}.");
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await TokenAsync(fx.HostA, a, basic: true, hints: false, ct);
        if (own.Status != HttpStatusCode.OK)
        {
            failures.Add($"{endpoint}: positive control failed: A's client got no token on A's host ({(int)own.Status}). {Short(own.Body)}");
            return failures;
        }

        var bearer = JsonDocument.Parse(own.Body).RootElement.GetProperty("access_token").GetString();
        using var client = TenancyFixture.Client(app, fx.HostB, bearer);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/kernel/me");
        request.Headers.Add("X-Test-Remote-Address", Caller);
        using var crossed = await client.SendAsync(request, ct);
        if (crossed.StatusCode != HttpStatusCode.Unauthorized)
        {
            failures.Add($"{endpoint}: A's client token on B's host: expected 401, got {(int)crossed.StatusCode}.");
        }

        return failures;
    }

    private async Task<(HttpStatusCode Status, string Body)> TokenAsync(string host, Material m, bool basic, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host);
        var path = "/api/iam/oauth/token" + (hints ? "?tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : string.Empty);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (basic)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(m.ClientId) + ":" + Uri.EscapeDataString(m.Secret))));
        }
        else
        {
            form["client_id"] = m.ClientId;
            form["client_secret"] = m.Secret;
        }

        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Add("X-Test-Remote-Address", Caller);
        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Tenant-Code", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
            request.Headers.Add("Forwarded", "host=" + fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>An administrator (SQL) and an API client made through the customer's own API, so its secret is real.</summary>
    private async Task<Material> MaterialAsync(string code, string host, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var n = Guid.NewGuid().ToString("N")[..12];
        await using (var c = await fx.OpenAdminAsync(code, ct))
        await using (var command = new NpgsqlCommand("""
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, c))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = admin });
            command.Parameters.Add(new NpgsqlParameter { Value = "oa" + n });
            command.Parameters.Add(new NpgsqlParameter { Value = system });
            await command.ExecuteNonQueryAsync(ct);
        }

        // A new client is held for a second person while sensitive changes are (the isolation customers' default): off for the moment, as AccessProbe does.
        await SensitiveAsync(code, false, ct);
        try
        {
            return await CreateClientAsync(code, host, admin, n, ct);
        }
        finally
        {
            await SensitiveAsync(code, true, ct);
        }
    }

    private async Task<Material> CreateClientAsync(string code, string host, Guid admin, string n, CancellationToken ct)
    {
        var name = "Probe oauth " + n;
        using var client = TenancyFixture.Client(app, host, fx.Tenancy.Token(code, user: admin));
        using var body = new StringContent(JsonSerializer.Serialize(new { name, scopes = Scopes, ipAllow = Callers, rateLimitPerMinute = 60, expiresAt = (DateTimeOffset?)null }),
            Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/iam/api-clients", body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException($"The probe could not make its API client: {(int)response.StatusCode} {Short(text)}");
        }

        using var made = JsonDocument.Parse(text);
        return new Material(made.RootElement.GetProperty("id").GetGuid(), made.RootElement.GetProperty("clientId").GetString()!, made.RootElement.GetProperty("secret").GetString()!, name);
    }

    private async Task SensitiveAsync(string code, bool on, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(code, ct);
        await using var command = new NpgsqlCommand("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, $2::jsonb, now(), $3, now(), $3)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        command.Parameters.Add(new NpgsqlParameter { Value = on ? "true" : "false" });
        command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";
}
