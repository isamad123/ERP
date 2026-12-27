using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the device registry (slice S1.61a): the person's own phones, step-up and the mobile policy (device-bound session tokens), the
/// administrators' list and decisions, and the phone's anonymous wipe confirmation. Each customer gets a person with a password, a pending phone with a live
/// device-bound session, and a revoked phone whose ended session waits for the wipe confirmation; both customers hold the mobile licence (set by the fixture). B's host and token
/// aimed at A's ids answer 404 (B's own lists 200 and showing nothing of A's); A's refresh token on B's host 401; crossed hosts and tokens 401; an unknown host
/// 404; A's database stays unchanged; A is served on its own host.
/// </summary>
public sealed class DeviceProbe(IsolationFixture fx, WebApplication app)
{
    private const string Password = "Probe-Device-Pass-1";

    private sealed record Material(Guid User, Guid Device, Guid Session, Guid RevokedDevice, string WipeRefresh, string Label);

    private sealed record Plan(string Path, Func<string?> Body, HttpStatusCode ForB, HttpStatusCode ForOwn, bool Self);

    public static bool Covers(string pattern) =>
        pattern.StartsWith("/api/iam/devices", StringComparison.Ordinal) || pattern.StartsWith("/api/iam/me/devices", StringComparison.Ordinal)
        || pattern is "/api/iam/step-up" or "/api/kernel/mobile/policy" or "/api/iam/auth/device-wipe";

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.User.ToString(), a.Device.ToString(), a.Session.ToString(), a.RevokedDevice.ToString(), a.Label };
        var plan = Target(endpoint, a);
        var method = new HttpMethod(endpoint.Method);
        var tokenA = plan.Self ? fx.Tenancy.SessionToken(fx.CodeA, a.User, a.Session, a.Device) : fx.Tenancy.Token(fx.CodeA);
        var tokenB = plan.Self ? fx.Tenancy.SessionToken(fx.CodeB, b.User, b.Session, b.Device) : fx.Tenancy.Token(fx.CodeB);
        var anonymous = endpoint.Pattern == "/api/iam/auth/device-wipe";
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, anonymous ? null : tokenB, method, plan.Path, plan.Body(), hints, ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (reply.Status != plan.ForB)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)plan.ForB}, got {(int)reply.Status}. {Short(reply.Body)}");
            }

            var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (leaked.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's data {string.Join(", ", leaked)}. {Short(reply.Body)}");
            }
        }

        var crossed = anonymous
            ? new (string, string, string?, HttpStatusCode)[] { ("unknown host", "unknown-" + fx.Tenancy.Suffix + ".erp.test", null, HttpStatusCode.NotFound) }
            :
            [
                ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
                ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
                ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
                ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
            ];
        foreach (var (label, host, token, status) in crossed)
        {
            var reply = await SendAsync(host, token, method, plan.Path, plan.Body(), hints: false, ct);
            if (reply.Status != status)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, anonymous ? null : tokenA, method, plan.Path, plan.Body(), hints: false, ct), r => (r.Status, r.Body));
        if (own.Status != plan.ForOwn)
        {
            failures.Add($"{endpoint}: positive control failed: A on its own host expected {(int)plan.ForOwn}, got {(int)own.Status}. {Short(own.Body)}");
        }

        return failures;
    }

    private static Plan Target(ApiEndpoint endpoint, Material a)
    {
        string Reason() => Json(new { reason = "probe" });
        return (endpoint.Method + " " + endpoint.Pattern.TrimEnd('/')) switch
        {
            "GET /api/iam/me/devices" => new Plan("/api/iam/me/devices", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "POST /api/iam/me/devices/{id:guid}/revoke" => new Plan($"/api/iam/me/devices/{a.Device}/revoke", Reason, HttpStatusCode.NotFound, HttpStatusCode.NoContent, true),
            "POST /api/iam/step-up" => new Plan("/api/iam/step-up", () => Json(new { currentPassword = Password }), HttpStatusCode.OK, HttpStatusCode.OK, true),
            "GET /api/kernel/mobile/policy" => new Plan("/api/kernel/mobile/policy", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "GET /api/iam/devices" => new Plan($"/api/iam/devices?userId={a.User}", () => null, HttpStatusCode.OK, HttpStatusCode.OK, false),
            "GET /api/iam/devices/{id:guid}" => new Plan($"/api/iam/devices/{a.Device}", () => null, HttpStatusCode.NotFound, HttpStatusCode.OK, false),
            "POST /api/iam/devices/{id:guid}/trust" => new Plan($"/api/iam/devices/{a.Device}/trust", Reason, HttpStatusCode.NotFound, HttpStatusCode.NoContent, false),
            "POST /api/iam/devices/{id:guid}/block" => new Plan($"/api/iam/devices/{a.Device}/block", Reason, HttpStatusCode.NotFound, HttpStatusCode.NoContent, false),
            "POST /api/iam/devices/{id:guid}/revoke" => new Plan($"/api/iam/devices/{a.Device}/revoke", Reason, HttpStatusCode.NotFound, HttpStatusCode.NoContent, false),
            "POST /api/iam/auth/device-wipe" => new Plan("/api/iam/auth/device-wipe", () => Json(new { refreshToken = a.WipeRefresh }), HttpStatusCode.Unauthorized, HttpStatusCode.NoContent, false),
            _ => throw new InvalidOperationException($"No probe target for device endpoint {endpoint.Key}; extend DeviceProbe."),
        };
    }

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        using var hasher = new Argon2idPasswordHasher();
        var system = BaselineSeed.SystemUserId;
        var user = Guid.CreateVersion7();
        var device = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var revoked = Guid.CreateVersion7();
        var ended = Guid.CreateVersion7();
        var name = "dev" + Guid.NewGuid().ToString("N")[..12];
        var label = "Probe phone " + Guid.NewGuid().ToString("N")[..10];
        var wipeRefresh = ended.ToString("N") + "." + OpaqueTokens.New();
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, user, name, system);
        await ExecAsync(c, "insert into iam.user_credentials (user_id, password_hash, hash_algorithm, password_changed_at, must_change, failed_attempts) values ($1, $2, $3, now(), false, 0)",
            ct, user, hasher.Hash(Password), hasher.Algorithm);
        await ExecAsync(c, """
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.0.0', $4, 'pending', '{}'::jsonb, now(), now(), now(), $2, now(), $2),
                   ($5, $2, $6, 'android', '1.0.0', $4, 'revoked', '{}'::jsonb, now(), now(), now(), $2, now(), $2)
            """, ct, device, user, OpaqueTokens.Hash(OpaqueTokens.New()), label, revoked, OpaqueTokens.Hash(OpaqueTokens.New()));
        await ExecAsync(c, "update iam.devices set revoked_at = now(), revoked_reason = 'probe', wipe_requested_at = now() where id = $1", ct, revoked);
        await ExecAsync(c, """
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, now(), now(), now() + interval '12 hours', $3, $4, now(), $2)
            """, ct, session, user, OpaqueTokens.Hash(OpaqueTokens.New()), device);
        await ExecAsync(c, """
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, revoked_at, revoked_reason, created_at, created_by)
            values ($1, $2, now(), now(), now() + interval '12 hours', $3, $4, now(), 'device_revoked', now(), $2)
            """, ct, ended, user, OpaqueTokens.Hash(wipeRefresh), revoked);
        return new Material(user, device, session, revoked, wipeRefresh, label);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string host, string? token, HttpMethod method, string pathAndQuery, string? body, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? pathAndQuery + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : pathAndQuery;
        using var request = new HttpRequestMessage(method, target) { Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };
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

    private static string Json(object body) => JsonSerializer.Serialize(body);

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";
}
