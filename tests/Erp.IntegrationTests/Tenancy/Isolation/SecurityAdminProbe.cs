using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the security administration endpoints of slice S1.74a: alert rules (FR-ADM-SEC-03), the security dashboard (SEC-01), the
/// access viewer (FR-ADM-ROL-05), the role export (ROL-12), the keys page (SEC-04), administrators' field classes (SEC-05) and the audit archives
/// (FR-KRN-AUD-05). Each customer gets an administrator, an alert rule, a role, two custom fields (one classified) and an archive row, each named with
/// a marker of its own. B's host and token aimed at A's ids answer 404 (or 400 when A's ids are only in the body), B's lists never name A's material;
/// crossed hosts and tokens 401; an unknown host 404; A's database is unchanged; A is served on its own host and its lists name A's material.
/// </summary>
public sealed class SecurityAdminProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Rule, string RuleCode, string RuleName, string RoleCode, string ClassedKey, string FreeKey, Guid Classification, string Reason, Guid Archive);

    private sealed record Plan(string Path, Func<HttpContent?> Content, HttpStatusCode ForB, HttpStatusCode ForOwn, string? OwnShows = null);

    /// <summary>Two fields with no class of their own (review S1.74a1 M2: custom fields take no class); each run ends the classes the run before gave them.</summary>
    private const string Units = "org.locations";

    private const string ClassedField = "region_code";

    private const string FreeField = "time_zone";

    /// <summary>Fields without a class that a probe run may classify, one per call (a field takes one class in force at a time).</summary>
    private static readonly string[] FreeFields = [FreeField, "latitude", "longitude"];

    public static bool Covers(string pattern) =>
        pattern.StartsWith("/api/iam/security-", StringComparison.Ordinal) || pattern is "/api/iam/access-explain" or "/api/iam/roles/export" or "/api/iam/keys" or "/api/iam/keys/field-key/rotation"
        || pattern.StartsWith("/api/cfg/field-classifications", StringComparison.Ordinal) || pattern.StartsWith("/api/aud/archives", StringComparison.Ordinal);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        var b = await MaterialAsync(fx.CodeB, ct);
        var markers = new[] { a.Admin.ToString(), a.Rule.ToString(), a.RuleCode, a.RuleName, a.RoleCode, a.Classification.ToString(), a.Reason, a.Archive.ToString() };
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

        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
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
        else if (plan.OwnShows is { } shown && !own.Body.Contains(shown, StringComparison.Ordinal))
        {
            failures.Add($"{endpoint}: positive control failed: A's answer does not name A's material {shown}. {Short(own.Body)}");
        }

        return failures;
    }

    private static Plan Target(ApiEndpoint endpoint, Material m)
    {
        var key = endpoint.Method + " " + endpoint.Pattern.TrimEnd('/');
        var next = 0;
        object Rule(string code) => new { code, name = "Probe alert", kind = "permission_change", recipientUserIds = new[] { m.Admin }, active = true, rowVersion = 1 };
        return key switch
        {
            "GET /api/iam/security-alert-rules" => new Plan("/api/iam/security-alert-rules", () => null, HttpStatusCode.OK, HttpStatusCode.OK, m.RuleName),
            // A's administrator as the recipient: unknown in B (400), a new rule in A (201).
            "POST /api/iam/security-alert-rules" => new Plan("/api/iam/security-alert-rules", () => Json(Rule("n" + Guid.NewGuid().ToString("N")[..12])), HttpStatusCode.BadRequest, HttpStatusCode.Created),
            "PUT /api/iam/security-alert-rules/{id:guid}" => new Plan($"/api/iam/security-alert-rules/{m.Rule}", () => Json(Rule(m.RuleCode)), HttpStatusCode.NotFound, HttpStatusCode.OK),
            "POST /api/iam/security-alert-rules/{id:guid}/end" => new Plan($"/api/iam/security-alert-rules/{m.Rule}/end", () => Json(new { }), HttpStatusCode.NotFound, HttpStatusCode.OK),
            "GET /api/iam/security-dashboard" => new Plan("/api/iam/security-dashboard", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "GET /api/iam/access-explain" => new Plan($"/api/iam/access-explain?userId={m.Admin}&permission=org.companies.read", () => null, HttpStatusCode.NotFound, HttpStatusCode.OK, m.Admin.ToString()),
            "GET /api/iam/roles/export" => new Plan($"/api/iam/roles/export?codes={m.RoleCode}", () => null, HttpStatusCode.OK, HttpStatusCode.OK, m.RoleCode),
            "GET /api/iam/keys" => new Plan("/api/iam/keys", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            // S1.74a2 (R-1380): the isolation host is SaaS, so both customers get the vendor's refusal (409) and nothing is held in either.
            "POST /api/iam/keys/field-key/rotation" => new Plan("/api/iam/keys/field-key/rotation", () => Json(new { reason = "probe" }), HttpStatusCode.Conflict, HttpStatusCode.Conflict),
            "GET /api/cfg/field-classifications" => new Plan("/api/cfg/field-classifications", () => null, HttpStatusCode.OK, HttpStatusCode.OK, m.Reason),
            // The same field in each customer: B's call classifies B's field only (A's database is checked unchanged), A's its own.
            "POST /api/cfg/field-classifications" => new Plan("/api/cfg/field-classifications", () => Json(new { resource = Units, fieldKey = FreeFields[next++ % FreeFields.Length], fieldClass = "personal", reason = "probe" }),
                HttpStatusCode.Created, HttpStatusCode.Created),
            "POST /api/cfg/field-classifications/{id:guid}/end" => new Plan($"/api/cfg/field-classifications/{m.Classification}/end", () => Json(new { reason = "probe" }), HttpStatusCode.NotFound, HttpStatusCode.Accepted),
            "GET /api/aud/archives" => new Plan("/api/aud/archives", () => null, HttpStatusCode.OK, HttpStatusCode.OK, m.Archive.ToString()),
            "POST /api/aud/archives/{id:guid}/verify" => new Plan($"/api/aud/archives/{m.Archive}/verify", () => null, HttpStatusCode.NotFound, HttpStatusCode.OK),
            _ => throw new InvalidOperationException($"No probe target for security administration endpoint {key}; extend SecurityAdminProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var n = Guid.NewGuid().ToString("N")[..12];
        var (admin, rule, role, classification, archive) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (ruleCode, ruleName, roleCode, reason) = ("p" + n, "Probe alert " + n, "probe_sec_" + n, "probe reason " + n);
        var (classed, free) = (ClassedField, FreeField);
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, admin, "sec" + n, system);
        await ExecAsync(c, """
            insert into iam.security_alert_rules (id, code, name, kind, recipient_user_ids, is_active, checked_until, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'permission_change', array[$4::uuid], true, now(), now(), $4, now(), $4)
            """, ct, rule, ruleCode, ruleName, admin);
        await ExecAsync(c, """
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Probe role"}', 'tenant', now(), $3, now(), $3)
            """, ct, role, roleCode, system);
        await ExecAsync(c, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'org.companies.read'", ct, role);
        await ExecAsync(c, """
            update cfg.field_classifications set ended_at = now(), ended_by = $3, updated_at = now(), updated_by = $3, row_version = row_version + 1
            where resource_type = $1 and field_key = any($2) and ended_at is null
            """, ct, Units, FreeFields.Append(classed).ToArray(), admin);
        await ExecAsync(c, """
            insert into cfg.field_classifications (id, resource_type, field_key, field_class, reason, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'personal', $4, now(), $5, now(), $5)
            """, ct, classification, Units, classed, reason, admin);

        // An archive row of a month long past (the file is not there, so A's own verification reports file_missing; the probe checks who may ask).
        for (var attempt = 0; ; attempt++)
        {
            var month = new DateOnly(1990 + RandomNumberGenerator.GetInt32(30), 1 + RandomNumberGenerator.GetInt32(12), 1);
            await using var insert = new NpgsqlCommand("""
                insert into aud.archives (id, table_name, month, row_count, file_id, file_sha256, archived_at, created_at, created_by)
                values ($1, 'access_log', $2, 0, $3, $4, now(), now(), $5) on conflict (table_name, month) do nothing
                """, c);
            foreach (var value in new object[] { archive, month, Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32), system })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            if (await insert.ExecuteNonQueryAsync(ct) == 1 || attempt > 20)
            {
                break;
            }
        }

        return new Material(admin, rule, ruleCode, ruleName, roleCode, classed, free, classification, reason, archive);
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
