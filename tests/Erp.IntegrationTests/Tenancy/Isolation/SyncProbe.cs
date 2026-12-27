using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Sync;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the sync endpoints (slice S1.61b): the delta sync, receipts, chunked uploads and push tokens (device-bound session tokens) and the
/// administrators' sync health. Each customer gets a person with a live phone session, a note the test sync source offers, a receipt, an open upload and a push
/// token. B's host and token aimed at A's ids answer 404 (or B's own data, showing nothing of A's); crossed hosts and tokens 401; an unknown host 404; A's database
/// stays unchanged; A is served on its own host.
/// </summary>
public sealed class SyncProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid User, Guid Device, Guid Session, Guid Upload, string Key, string NoteTitle, string Label);

    private sealed record Plan(string Path, Func<HttpContent?> Body, HttpStatusCode ForB, HttpStatusCode ForOwn, bool Self, IReadOnlyDictionary<string, string>? Headers = null);

    private static readonly byte[] Piece = Encoding.UTF8.GetBytes("0123456789");

    public static bool Covers(string pattern) =>
        pattern.StartsWith("/api/sync", StringComparison.Ordinal) || pattern.StartsWith("/api/ntf/push-tokens", StringComparison.Ordinal) || pattern == "/api/jobs/sync-health";

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.User.ToString(), a.Device.ToString(), a.Session.ToString(), a.Upload.ToString(), a.Key, a.NoteTitle, a.Label };
        var plan = Target(endpoint, a);
        var method = new HttpMethod(endpoint.Method);
        var tokenA = plan.Self ? fx.Tenancy.SessionToken(fx.CodeA, a.User, a.Session, a.Device) : fx.Tenancy.Token(fx.CodeA);
        var tokenB = plan.Self ? fx.Tenancy.SessionToken(fx.CodeB, b.User, b.Session, b.Device) : fx.Tenancy.Token(fx.CodeB);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, tokenB, method, plan, hints, ct);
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

        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
                 {
                     ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
                     ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
                     ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
                     ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
                 })
        {
            var reply = await SendAsync(host, token, method, plan, hints: false, ct);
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

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, tokenA, method, plan, hints: false, ct), r => (r.Status, r.Body));
        if (own.Status != plan.ForOwn)
        {
            failures.Add($"{endpoint}: positive control failed: A on its own host expected {(int)plan.ForOwn}, got {(int)own.Status}. {Short(own.Body)}");
        }

        return failures;
    }

    private static Plan Target(ApiEndpoint endpoint, Material a)
    {
        HttpContent Json(object body) => new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpContent Bytes()
        {
            var content = new ByteArrayContent(Piece);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return content;
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(Piece));
        return (endpoint.Method + " " + endpoint.Pattern.TrimEnd('/')) switch
        {
            "GET /api/sync/entities" => new Plan("/api/sync/entities", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "GET /api/sync/receipts" => new Plan($"/api/sync/receipts?key={a.Key}", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "GET /api/sync/{entity}" => new Plan($"/api/sync/{SyncTestSupport.Entity}", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "POST /api/sync/uploads" => new Plan("/api/sync/uploads", () => Json(new { ownerType = UserFilesOwner.Type, ownerId = a.User, fileName = "probe.png", size = 10, sha256 = sha }),
                HttpStatusCode.NotFound, HttpStatusCode.Created, true),
            "GET /api/sync/uploads/{id:guid}" => new Plan($"/api/sync/uploads/{a.Upload}", () => null, HttpStatusCode.NotFound, HttpStatusCode.OK, true),
            "PUT /api/sync/uploads/{id:guid}/chunks/{index:int}" => new Plan($"/api/sync/uploads/{a.Upload}/chunks/0", Bytes, HttpStatusCode.NotFound, HttpStatusCode.OK, true,
                new Dictionary<string, string> { ["X-Chunk-Sha256"] = sha }),
            "POST /api/sync/uploads/{id:guid}/complete" => new Plan($"/api/sync/uploads/{a.Upload}/complete", () => null, HttpStatusCode.NotFound, HttpStatusCode.Conflict, true),
            "POST /api/sync/uploads/{id:guid}/abort" => new Plan($"/api/sync/uploads/{a.Upload}/abort", () => null, HttpStatusCode.NotFound, HttpStatusCode.OK, true),
            "PUT /api/ntf/push-tokens" => new Plan("/api/ntf/push-tokens", () => Json(new { provider = RecordingPushProvider.ProviderCode, token = "probe-" + Guid.NewGuid().ToString("N") }),
                HttpStatusCode.OK, HttpStatusCode.OK, true),
            "GET /api/ntf/push-tokens" => new Plan("/api/ntf/push-tokens", () => null, HttpStatusCode.OK, HttpStatusCode.OK, true),
            "DELETE /api/ntf/push-tokens/{provider}" => new Plan($"/api/ntf/push-tokens/{RecordingPushProvider.ProviderCode}", () => null, HttpStatusCode.NotFound, HttpStatusCode.NoContent, true),
            "GET /api/jobs/sync-health" => new Plan("/api/jobs/sync-health", () => null, HttpStatusCode.OK, HttpStatusCode.OK, false),
            _ => throw new InvalidOperationException($"No probe target for sync endpoint {endpoint.Key}; extend SyncProbe."),
        };
    }

    /// <summary>A person with a live phone session, a synced note, a receipt, an open upload of one ten-byte piece and (customer A only) a push token.</summary>
    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        Guid user = Guid.CreateVersion7(), device = Guid.CreateVersion7(), session = Guid.CreateVersion7(), upload = Guid.CreateVersion7();
        var name = "syp" + Guid.NewGuid().ToString("N")[..12];
        var label = "Probe sync phone " + Guid.NewGuid().ToString("N")[..10];
        var key = "probe-key-" + Guid.NewGuid().ToString("N");
        var title = "Probe note " + Guid.NewGuid().ToString("N")[..10];
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, user, name, system);
        await ExecAsync(c, """
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.0.0', $4, 'trusted', '{}'::jsonb, now(), now(), now(), $2, now(), $2)
            """, ct, device, user, OpaqueTokens.Hash(OpaqueTokens.New()), label);
        await ExecAsync(c, """
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, now(), now(), now() + interval '12 hours', $3, $4, now(), $2)
            """, ct, session, user, OpaqueTokens.Hash(OpaqueTokens.New()), device);
        await ExecAsync(c, """
            insert into ntf.in_app_items (id, user_id, event_code, title, body, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'test.note', $3, 'probe body', now(), $2, now(), $2, 1)
            """, ct, Guid.CreateVersion7(), user, title);
        await ExecAsync(c, """
            insert into itg.client_actions (id, device_id, user_id, idempotency_key, request_hash, command, received_at, outcome, response_status, result_ref, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'probe', 'test.note.create', now(), 'accepted', 201, $5, now(), $3, now(), $3)
            """, ct, Guid.CreateVersion7(), device, user, key, upload.ToString());
        await ExecAsync(c, """
            insert into itg.upload_sessions (id, device_id, user_id, owner_type, owner_ref, file_name, is_sensitive, declared_size, declared_sha256, chunk_size, chunk_count, chunk_hashes,
                received_bytes, expires_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $3, 'probe.png', false, 10, $5, 262144, 1, '[null]'::jsonb, 0, now() + interval '1 day', 'open', now(), $3, now(), $3)
            """, ct, upload, device, user, UserFilesOwner.Type, Convert.ToHexStringLower(SHA256.HashData(Piece)));
        if (code != fx.CodeA)
        {
            return new Material(user, device, session, upload, key, title, label); // only A's phone holds a push token: B's delete of A's provider finds nothing
        }

        await ExecAsync(c, """
            insert into ntf.push_tokens (id, device_id, user_id, provider, token, token_hash, registered_at, failure_count, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, '\x00'::bytea, $5, now(), 0, 'active', now(), $3, now(), $3)
            """, ct, Guid.CreateVersion7(), device, user, RecordingPushProvider.ProviderCode, Guid.NewGuid().ToString("N"));
        return new Material(user, device, session, upload, key, title, label);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string host, string? token, HttpMethod method, Plan plan, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        var separator = plan.Path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? plan.Path + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : plan.Path;
        using var request = new HttpRequestMessage(method, target) { Content = plan.Body() };
        foreach (var (name, value) in plan.Headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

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
