using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the segregation-of-duties endpoints (slice S1.63c, Build item 17). Each customer gets an administrator, a user-scope rule with a
/// name of its own, a person who holds both of its sides (a conflict of the report) and a refused finding about that person. Then B's host and token aimed at A's
/// rule, person and findings answer what B would answer for records it does not have (lists of its own, 400 for a rule or conflict it does not have), never A's
/// names; crossed hosts and tokens 401; an unknown host 404; A's database stays unchanged; and A's own host reaches A's records (a change of A's rule is held
/// for a second person, 202; the acknowledgement is recorded, 200).
/// </summary>
public sealed class SodProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Rule, Guid Person, string RuleName, string PersonName);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn);

    private const string Left = "ref.holidays.read";
    private const string Right = "ref.calendars.read";

    public static bool Covers(string pattern) => pattern.StartsWith("/api/iam/sod", StringComparison.Ordinal);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.RuleName, a.PersonName, a.Rule.ToString(), a.Person.ToString() };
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
        const string Base = "/api/iam/sod";
        return key switch
        {
            "GET /api/iam/sod/suggestions" => new Plan($"{Base}/suggestions", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "GET /api/iam/sod/impact" => new Plan($"{Base}/impact?scope=user&left={Left}&right={Right}", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "GET /api/iam/sod/rules" => new Plan($"{Base}/rules?history=true", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "POST /api/iam/sod/rules" => new Plan($"{Base}/rules", () => Json(new
            {
                code = "probe." + Guid.NewGuid().ToString("N")[..10],
                name = new { en = "Probe", ur = "Probe" },
                severity = "warn",
                scope = "user",
                left = Left,
                right = Right,
                reason = "probe",
            }), HttpStatusCode.Accepted, HttpStatusCode.Accepted),
            "PUT /api/iam/sod/rules/{id:guid}" => new Plan($"{Base}/rules/{m.Rule}", () => Json(new { severity = "warn", reason = "probe", rowVersion = 1 }), HttpStatusCode.BadRequest, HttpStatusCode.Accepted),
            "POST /api/iam/sod/rules/{id:guid}/end" => new Plan($"{Base}/rules/{m.Rule}/end", () => Json(new { reason = "probe" }), HttpStatusCode.BadRequest, HttpStatusCode.Accepted),
            "GET /api/iam/sod/findings" => new Plan($"{Base}/findings?userId={m.Person}", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "GET /api/iam/sod/conflicts" => new Plan($"{Base}/conflicts", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "POST /api/iam/sod/conflicts/acknowledge" => new Plan($"{Base}/conflicts/acknowledge", () => Json(new { ruleId = m.Rule, userId = m.Person, note = "probe" }),
                HttpStatusCode.BadRequest, HttpStatusCode.OK),
            _ => throw new InvalidOperationException($"No probe target for segregation-of-duties endpoint {key}; extend SodProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var person = Guid.CreateVersion7();
        var rule = Guid.CreateVersion7();
        var role = Guid.CreateVersion7();
        var adminName = "adm" + Guid.NewGuid().ToString("N")[..12];
        var personName = "sodp" + Guid.NewGuid().ToString("N")[..12]; // unique to this customer's material, so it can be told from B's own
        var ruleName = "Probe rule " + Guid.NewGuid().ToString("N")[..10];
        await using var c = await fx.OpenAdminAsync(code, ct);
        foreach (var (id, name) in new[] { (admin, adminName), (person, personName) })
        {
            await ExecAsync(c, """
                insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
                """, ct, id, name, system);
        }

        await ExecAsync(c, """
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Probe role"}', 'tenant', now(), $3, now(), $3)
            """, ct, role, "r" + Guid.NewGuid().ToString("N")[..12], system);
        await ExecAsync(c, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", ct, role, new[] { Left, Right });
        await ExecAsync(c, """
            insert into iam.user_roles (id, user_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'probe', current_date - 1, now(), $4, now(), $4)
            """, ct, Guid.CreateVersion7(), person, role, system);
        await ExecAsync(c, """
            insert into iam.sod_rules (id, code, name_i18n, severity, scope, left_code, right_code, source, module_id, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, jsonb_build_object('en', $3::text, 'ur', $3::text), 'block', 'user', $4, $5, 'tenant', 'kernel', current_date - 1, now(), $6, now(), $6)
            """, ct, rule, "p." + Guid.NewGuid().ToString("N")[..12], ruleName, Left, Right, system);
        await ExecAsync(c, """
            insert into iam.sod_findings (id, rule_id, user_id, kind, outcome, left_code, right_code, action, detail, created_at, created_by)
            values ($1, $2, $3, 'assignment', 'refused', $4, $5, 'iam.role.assign', '{}'::jsonb, now(), $6)
            """, ct, Guid.CreateVersion7(), rule, person, Left, Right, admin);
        return new Material(admin, rule, person, ruleName, personName);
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
