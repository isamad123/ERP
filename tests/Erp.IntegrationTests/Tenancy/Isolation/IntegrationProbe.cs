using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the integration endpoints of slice S1.74d: file exchanges (FR-KRN-INT-06) and the connector manager (FR-ADM-INT-03). Each customer gets an administrator, a company, an SFTP server
/// with a check in its log, one outgoing exchange and one finished run. B's host and token aimed at A's ids answer 404 and never show A's names or addresses; crossed hosts and tokens 401; an unknown host 404;
/// A's database stays unchanged; and A is served on its own host.
/// </summary>
public sealed class IntegrationProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Exchange, Guid Run, Guid Company, Guid Connector, string Name, string Host);

    public static bool Covers(string pattern) => pattern.StartsWith("/api/itg/file-exchanges", StringComparison.Ordinal) || pattern.StartsWith("/api/itg/connector-catalogue", StringComparison.Ordinal);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.Exchange.ToString(), a.Run.ToString(), a.Connector.ToString(), a.Name, a.Host };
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
        const string Base = "/api/itg/file-exchanges";
        const string Catalogue = "/api/itg/connector-catalogue";
        // A body that fails validation: it reaches the handler in either customer and names nothing of A's that could be read back.
        object Bad() => new { name = "probe " + Guid.NewGuid().ToString("N")[..8], companyId = m.Company, direction = "outbound", transport = "folder", folder = "../up", fileName = "probe", source = "org.branches", format = "csv", frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi", rowVersion = 1 };
        const HttpStatusCode Ok = HttpStatusCode.OK;
        const HttpStatusCode None = HttpStatusCode.NotFound;
        const HttpStatusCode Bad400 = HttpStatusCode.BadRequest;
        return key switch
        {
            "GET /api/itg/file-exchanges" => new Plan(Base, () => null, Ok, Ok),
            "POST /api/itg/file-exchanges" => new Plan(Base, () => Json(Bad()), Bad400, Bad400),
            "GET /api/itg/file-exchanges/{id:guid}" => new Plan($"{Base}/{m.Exchange}", () => null, None, Ok),
            "PUT /api/itg/file-exchanges/{id:guid}" => new Plan($"{Base}/{m.Exchange}", () => Json(Bad()), None, Bad400),
            "POST /api/itg/file-exchanges/{id:guid}/pause" => new Plan($"{Base}/{m.Exchange}/pause", () => Json(new { }), None, Ok),
            "POST /api/itg/file-exchanges/{id:guid}/resume" => new Plan($"{Base}/{m.Exchange}/resume", () => Json(new { }), None, HttpStatusCode.Conflict),
            "POST /api/itg/file-exchanges/{id:guid}/run" => new Plan($"{Base}/{m.Exchange}/run", () => Json(new { }), None, HttpStatusCode.Accepted),
            "GET /api/itg/file-exchanges/{id:guid}/runs" => new Plan($"{Base}/{m.Exchange}/runs", () => null, None, Ok),
            // The probe's run keeps no copy (nothing was ever stored), so its owner is told so: the same status as in B, where the exchange itself is unknown (FileExchangeTests reads a real copy).
            "GET /api/itg/file-exchanges/{id:guid}/runs/{runId:guid}/file" => new Plan($"{Base}/{m.Exchange}/runs/{m.Run}/file", () => null, None, None),
            "GET /api/itg/connector-catalogue" => new Plan(Catalogue, () => null, Ok, Ok),
            "GET /api/itg/connector-catalogue/{code}/events" => new Plan($"{Catalogue}/sftp/events?connectorId={m.Connector}", () => null, None, Ok),
            "POST /api/itg/connector-catalogue/{code}/check" => new Plan($"{Catalogue}/sftp/check?connectorId={m.Connector}", () => Json(new { }), None, HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException($"No probe target for integration endpoint {key}; extend IntegrationProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var exchange = Guid.CreateVersion7();
        var run = Guid.CreateVersion7();
        var connector = Guid.CreateVersion7();
        var address = "sftp-" + Guid.NewGuid().ToString("N")[..10] + ".probe.test";
        var company = Guid.CreateVersion7();
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var exchangeName = "Probe exchange " + Guid.NewGuid().ToString("N")[..10]; // unique to this customer's material, so it can be told from B's own
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, admin, name, system);
        await ExecAsync(c, """
            insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Probe"}', 'Probe', 'PK', 'PKR', 'en', 'none', 'active', now(), $3, now(), $3)
            """, ct, company, "P" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), system);
        await ExecAsync(c, """
            insert into itg.connectors (id, code, name_i18n, kind, provider, config, credentials_ref, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Probe server"}', 'sftp', 'sftp', jsonb_build_object('host', $3::text, 'port', 22, 'username', 'probe', 'fingerprint', repeat('A', 43), 'auth', 'password'), 'probe', 'active', now(), $4, now(), $4)
            """, ct, connector, "sftp" + Guid.NewGuid().ToString("N")[..8], address, system);
        await ExecAsync(c, """
            insert into itg.connector_events (id, catalogue_code, connector_id, occurred_at, outcome, requested_by, created_at, created_by) values ($1, 'sftp', $2, now(), 'ok', $3, now(), $3)
            """, ct, Guid.CreateVersion7(), connector, admin);
        await ExecAsync(c, """
            insert into itg.file_exchanges (id, company_id, name, direction, content, transport, folder, owner_user_id, file_name, source, format, definition, frequency, run_time, time_zone, next_run_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'outbound', 'export', 'folder', '', $4, 'probe', 'org.branches', 'csv', '{}'::jsonb, 'daily', '08:00', 'Asia/Karachi', now() + interval '1 day', 'active', now(), $4, now(), $4)
            """, ct, exchange, company, exchangeName, admin);
        await ExecAsync(c, """
            insert into itg.file_exchange_runs (id, exchange_id, owner_user_id, due_at, status, file_name, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, now(), 'done', 'probe.csv', now(), $3, now(), $3)
            """, ct, run, exchange, admin);
        return new Material(admin, exchange, run, company, connector, exchangeName, address);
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
