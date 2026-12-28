using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the webhook endpoints (slice S1.74b, FR-KRN-INT-02): the manager under /api/itg/webhooks and the generated reads of the three tables. Each customer gets an administrator and one webhook endpoint with a dead delivery and
/// an attempt. Then B's host and token aimed at A's ids answer 404 (B's own list and a new endpoint in B 200 and 201); crossed hosts and tokens 401; an unknown host 404;
/// A's database stays unchanged; and A is served on its own host. 
/// </summary>
public sealed class WebhookProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Endpoint, Guid Delivery, string Url, string Name);

    public static bool Covers(string pattern) => pattern.StartsWith("/api/itg/webhooks", StringComparison.Ordinal) || pattern.StartsWith("/api/itg/webhook-", StringComparison.Ordinal);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.Endpoint.ToString(), a.Delivery.ToString(), a.Url, a.Name };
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
        const string Base = "/api/itg/webhooks";
        object Body() => new { name = "probe " + Guid.NewGuid().ToString("N")[..8], url = "https://probe.example.org/in", eventCodes = new[] { "workflow.task_assigned" } };
        const HttpStatusCode Ok = HttpStatusCode.OK;
        const HttpStatusCode None = HttpStatusCode.NotFound;
        return key switch
        {
            "GET /api/itg/webhooks/event-options" => new Plan(Base + "/event-options", () => null, Ok, Ok),
            "GET /api/itg/webhooks" => new Plan(Base, () => null, Ok, Ok),
            "POST /api/itg/webhooks" => new Plan(Base, () => Json(Body()), HttpStatusCode.Created, HttpStatusCode.Created),
            "PATCH /api/itg/webhooks/{id:guid}" => new Plan($"{Base}/{m.Endpoint}", () => Json(new { name = "renamed " + Guid.NewGuid().ToString("N")[..8] }), None, Ok),
            "POST /api/itg/webhooks/{id:guid}/rotate-secret" => new Plan($"{Base}/{m.Endpoint}/rotate-secret", () => Json(new { }), None, Ok),
            "POST /api/itg/webhooks/{id:guid}/enable" => new Plan($"{Base}/{m.Endpoint}/enable", () => Json(new { }), None, Ok),
            "POST /api/itg/webhooks/{id:guid}/disable" => new Plan($"{Base}/{m.Endpoint}/disable", () => Json(new { }), None, Ok),
            "POST /api/itg/webhooks/{id:guid}/test" => new Plan($"{Base}/{m.Endpoint}/test", () => Json(new { }), None, HttpStatusCode.Accepted),
            "GET /api/itg/webhooks/{id:guid}/deliveries" => new Plan($"{Base}/{m.Endpoint}/deliveries", () => null, None, Ok),
            "GET /api/itg/webhooks/deliveries/{deliveryId:guid}/attempts" => new Plan($"{Base}/deliveries/{m.Delivery}/attempts", () => null, None, Ok),
            "POST /api/itg/webhooks/deliveries/{deliveryId:guid}/replay" => new Plan($"{Base}/deliveries/{m.Delivery}/replay", () => Json(new { }), None, HttpStatusCode.Accepted),
            "GET /api/itg/webhook-endpoints" => new Plan("/api/itg/webhook-endpoints", () => null, Ok, Ok),
            "GET /api/itg/webhook-endpoints/{id:guid}" => new Plan($"/api/itg/webhook-endpoints/{m.Endpoint}", () => null, None, Ok),
            "GET /api/itg/webhook-deliveries" => new Plan("/api/itg/webhook-deliveries", () => null, Ok, Ok),
            "GET /api/itg/webhook-deliveries/{id:guid}" => new Plan($"/api/itg/webhook-deliveries/{m.Delivery}", () => null, None, Ok),
            "GET /api/itg/webhook-attempts" => new Plan("/api/itg/webhook-attempts", () => null, Ok, Ok),
            "GET /api/itg/webhook-attempts/{id:guid}" => new Plan($"/api/itg/webhook-attempts/{Guid.NewGuid()}", () => null, None, None),
            _ => throw new InvalidOperationException($"No probe target for webhook endpoint {key}; extend WebhookProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var endpoint = Guid.CreateVersion7();
        var delivery = Guid.CreateVersion7();
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var endpointName = "Probe hook " + Guid.NewGuid().ToString("N")[..10]; // unique to this customer's material, so it can be told from B's own
        var url = "https://probe-" + Guid.NewGuid().ToString("N")[..12] + ".example.org/in";
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, admin, name, system);
        await ExecAsync(c, """
            insert into itg.webhook_endpoints (id, name, url, event_codes, secret_ref, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, array['workflow.task_assigned'], 'tenants/probe/webhooks/none', 'active', now(), $4, now(), $4)
            """, ct, endpoint, endpointName, url, admin);
        await ExecAsync(c, """
            insert into itg.webhook_deliveries (id, endpoint_id, event_id, event_code, payload, status, attempts, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'workflow.task_assigned', '{}'::jsonb, 'dead', 1, now(), $4, now(), $4)
            """, ct, delivery, endpoint, Guid.CreateVersion7(), admin);
        await ExecAsync(c, """
            insert into itg.webhook_attempts (id, delivery_id, attempt_no, attempted_at, http_status, created_at, created_by)
            values ($1, $2, 1, now(), 500, now(), $3)
            """, ct, Guid.CreateVersion7(), delivery, admin);
        return new Material(admin, endpoint, delivery, url, endpointName);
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
