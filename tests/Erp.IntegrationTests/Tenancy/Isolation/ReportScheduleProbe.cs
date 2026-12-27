using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the webhook endpoints (slice S1.74b2, FR-ADM-OPS-10): the manager under /api/itg/scheduled-reports. Each customer gets an administrator, a company, one schedule and one failed run. Then B's host and token aimed at A's ids answer 404 (B's own list and a new endpoint in B 200 and 201); crossed hosts and tokens 401; an unknown host 404;
/// A's database stays unchanged; and A is served on its own host. 
/// </summary>
public sealed class ReportScheduleProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Schedule, Guid Company, string Name);

    public static bool Covers(string pattern) => pattern.StartsWith("/api/itg/scheduled-reports", StringComparison.Ordinal);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.Schedule.ToString(), a.Name };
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
        const string Base = "/api/itg/scheduled-reports";
        // A body that fails validation: it reaches the handler in either customer and names nothing of A's that could be read back.
        object Bad() => new { name = "probe " + Guid.NewGuid().ToString("N")[..8], source = "org.branches", format = "csv", companyId = m.Company, recipients = new[] { m.Admin }, frequency = "daily", runTime = "25:99", timeZone = "Asia/Karachi" };
        const HttpStatusCode Ok = HttpStatusCode.OK;
        const HttpStatusCode None = HttpStatusCode.NotFound;
        const HttpStatusCode Bad400 = HttpStatusCode.BadRequest;
        return key switch
        {
            "GET /api/itg/scheduled-reports" => new Plan(Base, () => null, Ok, Ok),
            "GET /api/itg/scheduled-reports/failures" => new Plan(Base + "/failures", () => null, Ok, Ok),
            "POST /api/itg/scheduled-reports" => new Plan(Base, () => Json(Bad()), Bad400, Bad400),
            "GET /api/itg/scheduled-reports/{id:guid}" => new Plan($"{Base}/{m.Schedule}", () => null, None, Ok),
            "PUT /api/itg/scheduled-reports/{id:guid}" => new Plan($"{Base}/{m.Schedule}", () => Json(Bad()), Bad400, Bad400),
            "POST /api/itg/scheduled-reports/{id:guid}/pause" => new Plan($"{Base}/{m.Schedule}/pause", () => Json(new { }), None, Ok),
            "POST /api/itg/scheduled-reports/{id:guid}/resume" => new Plan($"{Base}/{m.Schedule}/resume", () => Json(new { }), None, Bad400),
            "GET /api/itg/scheduled-reports/{id:guid}/runs" => new Plan($"{Base}/{m.Schedule}/runs", () => null, None, Ok),
            "DELETE /api/itg/scheduled-reports/{id:guid}" => new Plan($"{Base}/{Guid.NewGuid()}", () => null, None, None),
            _ => throw new InvalidOperationException($"No probe target for report schedule endpoint {key}; extend ReportScheduleProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var schedule = Guid.CreateVersion7();
        var company = Guid.CreateVersion7();
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var scheduleName = "Probe report " + Guid.NewGuid().ToString("N")[..10]; // unique to this customer's material, so it can be told from B's own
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
            insert into itg.report_schedules (id, company_id, name, source, format, definition, recipients, frequency, run_time, time_zone, next_run_at, status, consecutive_failures, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 'org.branches', 'csv', '{}'::jsonb, array[$4]::uuid[], 'daily', '08:00', 'Asia/Karachi', now() + interval '1 day', 'active', 0, now(), $4, now(), $4, 1)
            """, ct, schedule, company, scheduleName, admin);
        await ExecAsync(c, """
            insert into itg.report_schedule_runs (id, schedule_id, recipient_user_id, due_at, status, error_key, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, now(), 'failed', 'errors.export.unknown', now(), $3, now(), $3, 1)
            """, ct, Guid.CreateVersion7(), schedule, admin);
        return new Material(admin, schedule, company, scheduleName);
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
