using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the numbering endpoints (slice S1.08). Each customer gets fresh material: a company of its
/// own with one unused scheme. Then, as for the access endpoints (<see cref="AccessProbe"/>):
/// <list type="number">
/// <item>B's host and token aimed at A's ids (route, query, body), with and without headers naming A: actions on A's
/// scheme and A's void report are 404; a create naming A's company is refused; the document-type list answers B with
/// nothing of A's; never 5xx.</item>
/// <item>Crossed host and token, missing or forged token: 401; unknown host: 404.</item>
/// <item>A's database is unchanged; then a positive control on A's own host shows the endpoint works for A.</item>
/// </list>
/// </summary>
public sealed class NumberingProbe(IsolationFixture fx, WebApplication app)
{
    private sealed record Material(Guid CompanyId, Guid SchemeId);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        await MaterialAsync(fx.CodeB, ct);
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        var markers = new[] { a.CompanyId.ToString(), a.SchemeId.ToString() };
        var method = new HttpMethod(endpoint.Method);
        var (path, body) = Target(endpoint, a);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, tokenB, method, path, body, hints, ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind is EndpointKind.NumberingRecordAction or EndpointKind.NumberingQuery && reply.Status != HttpStatusCode.NotFound)
            {
                failures.Add($"{endpoint} [{label}]: expected 404 for A's scheme, got {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.NumberingCreate && (int)reply.Status is >= 200 and < 300)
            {
                failures.Add($"{endpoint} [{label}]: a scheme for A's company was created on B's host ({(int)reply.Status}). {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.NumberingCatalog && reply.Status != HttpStatusCode.OK)
            {
                failures.Add($"{endpoint} [{label}]: B's own list was refused ({(int)reply.Status}); the path was not exercised. {Short(reply.Body)}");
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
            var reply = await SendAsync(host, token, method, path, body, hints: false, ct);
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

        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, tokenA, method, path, body, hints: false, ct), r => (r.Status, r.Body));
        if ((int)own.Status is < 200 or >= 300)
        {
            failures.Add($"{endpoint}: positive control failed: A was not served on its own host ({(int)own.Status}). {Short(own.Body)}");
        }

        return failures;
    }

    private static (string Path, string? Body) Target(ApiEndpoint endpoint, Material m)
    {
        var path = endpoint.Pattern.Replace("{id:guid}", m.SchemeId.ToString(), StringComparison.Ordinal);
        var key = endpoint.Method + " " + endpoint.Pattern;
        return key switch
        {
            "POST /api/cfg/numbering/schemes" => (path, Json(new { companyId = m.CompanyId, documentType = "hrm.expense_claim_no", pattern = "XC-{yyyy}-{seq:5}", resetRule = "yearly", gapFree = false, startValue = 1 })),
            "PUT /api/cfg/numbering/schemes/{id:guid}" => (path, Json(new { pattern = "LP-{yyyy}-{seq:5}", resetRule = "yearly", gapFree = false, startValue = 1, rowVersion = 1 })),
            "POST /api/cfg/numbering/schemes/{id:guid}/retire" => (path, Json(new { rowVersion = 1 })),
            "GET /api/cfg/numbering/document-types" => ($"{path}?companyId={m.CompanyId}", null),
            "GET /api/cfg/numbering/void-report" => ($"{path}?schemeId={m.SchemeId}", null),
            _ => throw new InvalidOperationException($"No probe target for numbering endpoint {key}; extend NumberingProbe."),
        };
    }

    /// <summary>A company of the customer's own (no default schemes) with one unused scheme, written as the database owner would.</summary>
    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var (company, scheme) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var companyCode = "NP" + Guid.NewGuid().ToString("N")[..8];
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Probe company"}', 'Probe company', 'PK', 'PKR', 'en', 'none', 'active', now(), $3, now(), $3)
            """, ct, company, companyCode, system);
        await ExecAsync(c, """
            insert into cfg.numbering_schemes (id, company_id, document_type, pattern, reset_rule, gap_free, start_value, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'hrm.loan_no', 'LN-{yyyy}-{seq:5}', 'yearly', false, 1, 'active', now(), $3, now(), $3)
            """, ct, scheme, company, system);
        return new Material(company, scheme);
    }

    private async Task<Reply> SendAsync(string host, string? token, HttpMethod method, string pathAndQuery, string? body, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? pathAndQuery + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : pathAndQuery;
        using var request = new HttpRequestMessage(method, target);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Tenant-Code", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
            request.Headers.Add("Forwarded", "host=" + fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params object[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";

    private sealed record Reply(HttpStatusCode Status, string Body);
}
