#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of document sending and signing, printers, print jobs and the print agent (FR-KRN-DOC-07, -09 to -11). Each customer gets a
/// printer bound to an API client of its own, a generated document and print jobs. B's host and caller aimed at A's ids are refused (404, or 400 where
/// A's id is only a value in B's own request), A's database stays unchanged, and A is served on its own host.
/// </summary>
public sealed class DocumentPrintProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid Admin, Guid Client, string Key, Guid Printer, Guid Document, Guid Queued, Guid Taken, Guid Template);

    private sealed record Plan(HttpMethod Method, string Path, Func<HttpContent?> Content, bool Agent, HttpStatusCode ForB, HttpStatusCode ForOwn);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, fx.HostA, ct);
        var b = await MaterialAsync(fx.CodeB, fx.HostB, ct);
        var plan = Target(endpoint, a);
        var markers = new[] { a.Printer, a.Document, a.Queued, a.Taken, a.Client }.Select(g => g.ToString()).ToList();
        var tokenA = fx.Tenancy.Token(fx.CodeA, user: a.Admin);
        var tokenB = fx.Tenancy.Token(fx.CodeB, user: b.Admin);
        var authA = plan.Agent ? "ApiKey " + a.Key : "Bearer " + tokenA;
        var authB = plan.Agent ? "ApiKey " + b.Key : "Bearer " + tokenB;
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B caller + headers/query naming A" : "B host + B caller";
            var reply = await SendAsync(fx.HostB, authB, plan, hints, ct);
            // B's claim takes B's one waiting job the first time and finds nothing the second: both are B's own.
            if (reply.Status != plan.ForB && !(hints && plan.ForB == HttpStatusCode.OK && reply.Status == HttpStatusCode.NoContent))
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)plan.ForB}, got {(int)reply.Status}. {Short(reply.Body)}");
            }

            var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (leaked.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's data {string.Join(", ", leaked)}. {Short(reply.Body)}");
            }
        }

        // Checked here: the crossed calls below reach A's own host, which records a refused key in A's security log.
        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var crossed = new List<(string Label, string Host, string? Auth, HttpStatusCode Status)>
        {
            ("A host + B caller", fx.HostA, authB, HttpStatusCode.Unauthorized),
            ("B host + A caller", fx.HostB, authA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("unknown host + A caller", "unknown-" + fx.Tenancy.Suffix + ".erp.test", authA, HttpStatusCode.NotFound),
        };
        foreach (var (label, host, auth, status) in crossed)
        {
            var reply = await SendAsync(host, auth, plan, hints: false, ct);
            if (reply.Status != status)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        // A person of A on an agent route is refused (and that refusal is logged in A, so it comes after the unchanged-database check).
        if (plan.Agent && (await SendAsync(fx.HostA, "Bearer " + tokenA, plan, hints: false, ct)).Status != HttpStatusCode.Forbidden)
        {
            failures.Add($"{endpoint}: a person was not refused on the agent route.");
        }

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, authA, plan, hints: false, ct), r => (r.Status, r.Body));
        if (own.Status != plan.ForOwn)
        {
            failures.Add($"{endpoint}: positive control failed: A on its own host expected {(int)plan.ForOwn}, got {(int)own.Status}. {Short(own.Body)}");
        }

        return failures;
    }

    private static Plan Target(ApiEndpoint endpoint, Material m)
    {
        var key = endpoint.Method + " " + endpoint.Pattern.TrimEnd('/');
        object Printer(Guid client, long? version = null) => new { code = "p" + Guid.NewGuid().ToString("N")[..10], name = "Probe", kind = "document", apiClientId = client, rowVersion = version };
        static Plan Person(HttpMethod method, string path, Func<object?> body, HttpStatusCode forB, HttpStatusCode forOwn) =>
            new(method, path, () => body() is { } b ? Json(b) : null, false, forB, forOwn);
        static Plan Agent(HttpMethod method, string path, Func<object?> body, HttpStatusCode forB, HttpStatusCode forOwn) =>
            new(method, path, () => body() is { } b ? Json(b) : null, true, forB, forOwn);
        return key switch
        {
            // A's probe document belongs to no record type, so even A cannot read its file (404); B's caller never finds the id.
            "POST /api/doc/generated/{id:guid}/send" => Person(HttpMethod.Post, $"/api/doc/generated/{m.Document}/send", () => new { }, HttpStatusCode.NotFound, HttpStatusCode.NotFound),
            "POST /api/doc/generated/{id:guid}/sign" => Person(HttpMethod.Post, $"/api/doc/generated/{m.Document}/sign", () => new { }, HttpStatusCode.NotFound, HttpStatusCode.NotFound),
            "GET /api/doc/printers" => Person(HttpMethod.Get, "/api/doc/printers", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "POST /api/doc/printers" => Person(HttpMethod.Post, "/api/doc/printers", () => Printer(m.Client), HttpStatusCode.BadRequest, HttpStatusCode.Created),
            "PUT /api/doc/printers/{id:guid}" => Person(HttpMethod.Put, $"/api/doc/printers/{m.Printer}", () => Printer(m.Client, 1), HttpStatusCode.NotFound, HttpStatusCode.OK),
            "GET /api/doc/print-jobs" => Person(HttpMethod.Get, "/api/doc/print-jobs", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "POST /api/doc/print-jobs" => Person(HttpMethod.Post, "/api/doc/print-jobs", () => new { templateId = m.Template, ownerIds = new[] { Guid.NewGuid() } }, HttpStatusCode.NotFound, HttpStatusCode.BadRequest),
            "POST /api/doc/print-jobs/{id:guid}/reprint" => Person(HttpMethod.Post, $"/api/doc/print-jobs/{m.Taken}/reprint", () => new { reason = "probe" }, HttpStatusCode.NotFound, HttpStatusCode.Gone),
            "POST /api/doc/print-jobs/{id:guid}/cancel" => Person(HttpMethod.Post, $"/api/doc/print-jobs/{m.Taken}/cancel", () => new { }, HttpStatusCode.NotFound, HttpStatusCode.OK),
            "POST /api/doc/print-agent/jobs/claim" => Agent(HttpMethod.Post, "/api/doc/print-agent/jobs/claim", () => null, HttpStatusCode.OK, HttpStatusCode.OK),
            "GET /api/doc/print-agent/jobs/{id:guid}/content" => Agent(HttpMethod.Get, $"/api/doc/print-agent/jobs/{m.Taken}/content", () => null, HttpStatusCode.NotFound, HttpStatusCode.Gone),
            "POST /api/doc/print-agent/jobs/{id:guid}/result" => Agent(HttpMethod.Post, $"/api/doc/print-agent/jobs/{m.Taken}/result", () => new { ok = true }, HttpStatusCode.NotFound, HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException($"No probe target for document endpoint {key}; extend DocumentPrintProbe."),
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<Material> MaterialAsync(string code, string host, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var admin = Guid.CreateVersion7();
        var name = "prn" + Guid.NewGuid().ToString("N")[..12];
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, admin, name, system);
        await ExecAsync(c, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, updated_at, updated_by, created_at, created_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, ct, Guid.CreateVersion7(), system);
        Guid client;
        string key;
        using (var http = TenancyFixture.Client(app, host, fx.Tenancy.Token(code, user: admin)))
        {
            using var made = await http.PostAsync(new Uri("/api/iam/api-clients", UriKind.Relative), Json(new { name = "Agent " + name, scopes = new[] { "doc.print_jobs.agent" }, ipAllow = new[] { "10.0.0.0/8" }, rateLimitPerMinute = 600 }), ct);
            var text = await made.Content.ReadAsStringAsync(ct);
            if (made.StatusCode != HttpStatusCode.Created)
            {
                throw new InvalidOperationException($"The probe's API client was not created: {(int)made.StatusCode} {text}");
            }

            using var json = JsonDocument.Parse(text);
            (client, key) = (json.RootElement.GetProperty("id").GetGuid(), json.RootElement.GetProperty("apiKey").GetString()!);
        }

        await ExecAsync(c, "update cfg.setting_values set value = 'true'::jsonb where setting_key = 'iam.maker_checker.sensitive_roles' and layer = 'tenant' and scope_id is null", ct); // the other probes' changes wait for a second person again

        var (template, version, file, document, printer, queued, taken) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var company = await ScalarAsync(c, "select id from org.companies where not is_deleted order by created_at limit 1", ct);
        await ExecAsync(c, "insert into doc.templates (id, code, name_i18n, kind, entity_type, language, source, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', 'form', 'probe.records', 'en', 'tenant', true, now(), $3, now(), $3)", ct, template, "probe_t_" + name, system);
        await ExecAsync(c, "insert into doc.template_versions (id, template_id, version, status, output_format, body, created_at, created_by, updated_at, updated_by) values ($1, $2, 1, 'active', 'text', 'probe', now(), $3, now(), $3)", ct, version, template, system);
        await ExecAsync(c, "update doc.templates set active_version_id = $2 where id = $1", ct, template, version);
        await ExecAsync(c, """
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, document_type, is_sensitive, status, legal_hold, key_version, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'probe.records', $3, 'probe.txt', 'text/plain', 5, 'x', 'probe/' || $1::text, 1, 'probe', false, 'clean', false, 1, now(), $4, now(), $4)
            """, ct, file, company, Guid.CreateVersion7(), system);
        await ExecAsync(c, "insert into doc.generated_documents (id, company_id, template_version_id, owner_type, owner_id, file_id, is_password_protected, created_at, created_by) values ($1, $2, $3, 'probe.records', $4, $5, false, now(), $6)", ct, document, company, version, Guid.CreateVersion7(), file, system);
        await ExecAsync(c, "insert into doc.printers (id, code, name, kind, routes, api_client_id, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, 'Probe', 'document', '[]', $3, true, now(), $4, now(), $4)", ct, printer, "probe_p_" + name, client, system);
        // The queued job has a content file row (its type is told to the agent); the taken one has none, so its content is gone (410) for its own agent.
        await ExecAsync(c, "insert into doc.print_jobs (id, company_id, printer_id, generated_document_id, spool_file_id, copies, attempts, status, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, $5, 1, 0, 'queued', now(), $6, now(), $6)", ct, queued, company, printer, document, file, system);
        await ExecAsync(c, "insert into doc.print_jobs (id, company_id, printer_id, generated_document_id, copies, attempts, status, taken_at, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, 1, 1, 'taken', now() + interval '1 day', now(), $5, now(), $5)", ct, taken, company, printer, document, system);
        return new Material(admin, client, key, printer, document, queued, taken, template);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string host, string? authorization, Plan plan, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host);
        var separator = plan.Path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? plan.Path + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : plan.Path;
        using var request = new HttpRequestMessage(plan.Method, target) { Content = plan.Content() };
        request.Headers.Add("X-Test-Remote-Address", "10.1.2.3");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task<Guid> ScalarAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (Guid)(await command.ExecuteScalarAsync(ct))!;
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
