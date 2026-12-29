using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the portable export endpoints (slice S1.74b2, FR-ADM-DAT-09): B's host and token aimed at A's export answer 404, crossed hosts and tokens 401,
/// an unknown host 404, A's database stays unchanged, and A is served on its own host.
/// </summary>
public sealed class PortableExportProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Export, Guid Request, string Reason);

    public static bool Covers(string pattern) => pattern.StartsWith("/api/itg/portable-exports", StringComparison.Ordinal);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.Export.ToString(), a.Reason };
        var method = new HttpMethod(endpoint.Method);
        var plan = Target(endpoint, a);
        var tokenA = fx.Tenancy.Token(fx.CodeA, user: a.Admin);
        var tokenB = fx.Tenancy.Token(fx.CodeB, user: b.Admin);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, tokenB, method, plan.Path, plan.Content(), hints, ct);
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
            var reply = await SendAsync(host, token, method, plan.Path, plan.Content(), hints: false, ct);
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

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, tokenA, method, plan.Path, plan.Content(), hints: false, ct), r => (r.Status, r.Body));
        if (own.Status != plan.ForOwn)
        {
            failures.Add($"{endpoint}: positive control failed: A on its own host expected {(int)plan.ForOwn}, got {(int)own.Status}. {Short(own.Body)}");
        }

        return failures;
    }

    private static Plan Target(ApiEndpoint endpoint, Material m)
    {
        var key = endpoint.Method + " " + endpoint.Pattern.TrimEnd('/');
        const string Base = "/api/itg/portable-exports";
        const HttpStatusCode Ok = HttpStatusCode.OK;
        const HttpStatusCode None = HttpStatusCode.NotFound;
        return key switch
        {
            "GET /api/itg/portable-exports/waiting" => new Plan(Base + "/waiting", () => null, Ok, Ok),
            // G19: neither customer is closed; naming A's copy changes nothing in B and tells nothing about it.
            "GET /api/itg/portable-exports/closing" => new Plan(Base + "/closing", () => null, Ok, Ok),
            "POST /api/itg/portable-exports/declined" => new Plan(Base + "/declined", () => Json(new { reason = "no copy is wanted" }), HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "POST /api/itg/portable-exports/{id:guid}/received" => new Plan($"{Base}/{m.Export}/received", () => Json(new { leftOutRead = true }), HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "GET /api/itg/portable-exports/rights" => new Plan(Base + "/rights", () => null, HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "POST /api/itg/portable-exports/rights" => new Plan(Base + "/rights", () => Json(new { user = m.Admin, roleId = m.Admin, reason = "probe" }), HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "POST /api/itg/portable-exports/rights/{requestId:guid}/approve" => new Plan($"{Base}/rights/{m.Request}/approve", () => Json(new { reason = "probe" }), HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "GET /api/itg/portable-exports" => new Plan(Base, () => null, Ok, Ok),
            // A blank reason reaches the handler in either customer and asks for nothing.
            "POST /api/itg/portable-exports" => new Plan(Base, () => Json(new { reason = " " }), HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            // A's own request: A is refused as its maker (nobody approves their own), B does not learn that it exists.
            "POST /api/itg/portable-exports/approvals/{requestId:guid}/approve" => new Plan($"{Base}/approvals/{m.Request}/approve", () => Json(new { reason = "probe" }), None, HttpStatusCode.Forbidden),
            "POST /api/itg/portable-exports/{id:guid}/start" => new Plan($"{Base}/{m.Export}/start", () => Json(new { }), None, HttpStatusCode.Conflict),
            "GET /api/itg/portable-exports/{id:guid}" => new Plan($"{Base}/{m.Export}", () => null, None, Ok),
            // A's row is still waiting, so A is told it is not ready; B does not learn that it exists.
            "GET /api/itg/portable-exports/{id:guid}/parts/{part:int}" => new Plan($"{Base}/{m.Export}/parts/1", () => null, None, HttpStatusCode.Conflict),
            _ => throw new InvalidOperationException($"No probe target for portable export endpoint {key}; extend PortableExportProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var export = Guid.CreateVersion7();
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var reason = "Probe export " + Guid.NewGuid().ToString("N")[..10]; // unique to this customer's material, so it can be told from B's own
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, admin, name, system);
        await ExecAsync(c, """
            insert into itg.portable_exports (id, status, requested_by, approved_by, request_id, reason, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, 'queued', $2, $3, $4, $5, now(), $2, now(), $2, 1)
            """, ct, export, admin, system, Guid.CreateVersion7(), reason);
        var request = Guid.CreateVersion7();
        await ExecAsync(c, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, status, requested_by, reason, created_at, created_by, updated_at, updated_by)
            values ($1, 'itg.portable_export', 'itg.portable_exports', $2, '{"all":true}', 'pending', $3, 'probe', now(), $3, now(), $3)
            """, ct, request, Guid.CreateVersion7(), admin);
        return new Material(admin, export, request, reason);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string host, string? token, HttpMethod method, string pathAndQuery, HttpContent? content, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? pathAndQuery + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : pathAndQuery;
        using var request = new HttpRequestMessage(method, target) { Content = content };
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
