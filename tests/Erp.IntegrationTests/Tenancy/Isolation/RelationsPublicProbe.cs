using System.Net;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Relations;
using Microsoft.AspNetCore.Builder;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the public anonymous-report endpoints (slice S1.72b; D-02, finding 5; threat model docs/security/employee-relations-threat-model.md). Both
/// customers open their report page with a case type that takes anonymous reports (its intake the probe's token user, given a current employment); customer A also gets a
/// report sent through A's own page, and so a code. Then, for the endpoint under test:
/// <list type="number">
/// <item>B's host (with and without headers and query naming A) aimed at A's material: B's page lists only B's types; A's type and A's form token are refused (400); A's
/// code, even with a form token valid on B, is "not found" (404); nothing of A's appears in any answer; never 5xx.</item>
/// <item>An unknown host: 404.</item>
/// <item>A's database is unchanged by all of the above; then a positive control on A's own host shows the endpoint works for A.</item>
/// </list>
/// </summary>
public sealed class RelationsPublicProbe(IsolationFixture fx, WebApplication app)
{
    private const string Address = "203.0.113.78";
    private const string B = RelationsSupport.Base;

    private sealed record Material(Guid Type, string TypeName, string Token, string Code, Guid Case);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, fx.HostA, report: true, ct);
        var b = await MaterialAsync(fx.CodeB, fx.HostB, report: false, ct);
        var markers = new[] { a.Type.ToString(), a.TypeName, a.Code, a.Code.Replace("-", string.Empty, StringComparison.Ordinal), a.Case.ToString() };
        var method = new HttpMethod(endpoint.Method);
        var (body, expected) = Crossed(endpoint, a, b);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);
        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + headers/query naming A" : "B host";
            var target = endpoint.Pattern + (hints ? "?tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : string.Empty);
            var reply = await CareersSupport.SendAsync(app, fx.HostB, method, target, body, address: Address,
                headers: hints ? [("X-Tenant", fx.CodeA), ("X-Tenant-Code", fx.CodeA), ("X-Forwarded-Host", fx.HostA), ("Forwarded", "host=" + fx.HostA)] : null, ct: ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (reply.Status != expected)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)expected}, got {(int)reply.Status}. {Short(reply.Body)}");
            }

            var found = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the answer contains customer A's data {string.Join(", ", found)}. {Short(reply.Body)}");
            }
        }

        var unknown = await CareersSupport.SendAsync(app, "unknown-" + fx.Tenancy.Suffix + ".erp.test", method, endpoint.Pattern, body, address: Address, ct: ct);
        if (unknown.Status != HttpStatusCode.NotFound)
        {
            failures.Add($"{endpoint} [unknown host]: expected 404, got {(int)unknown.Status}.");
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var own = await PositiveControlAsync(endpoint, a, ct);
        if (own is not null)
        {
            failures.Add($"{endpoint}: positive control failed: {own}");
        }

        return failures;
    }

    /// <summary>B's call aimed at A's material and the answer it must get.</summary>
    private static (object? Body, HttpStatusCode Expected) Crossed(ApiEndpoint endpoint, Material a, Material b) => (endpoint.Method + " " + endpoint.Pattern) switch
    {
        "GET /api/public/relations" => (null, HttpStatusCode.OK),
        "POST /api/public/relations/reports" => (new { typeId = a.Type, summary = "Probe report aimed at A", formToken = a.Token }, HttpStatusCode.BadRequest),
        "POST /api/public/relations/reports/status" => (new { code = a.Code }, HttpStatusCode.NotFound),
        "POST /api/public/relations/reports/messages" => (new { code = a.Code, text = "Probe message aimed at A", formToken = b.Token }, HttpStatusCode.NotFound),
        _ => throw new InvalidOperationException($"No probe target for public report endpoint {endpoint}; extend RelationsPublicProbe."),
    };

    /// <summary>On A's own host the endpoint answers A: the page lists A's type, a report is taken, A's code shows its status and takes a message.</summary>
    private async Task<string?> PositiveControlAsync(ApiEndpoint endpoint, Material a, CancellationToken ct)
    {
        var method = new HttpMethod(endpoint.Method);
        var (body, expected, needle) = (endpoint.Method + " " + endpoint.Pattern) switch
        {
            "GET /api/public/relations" => ((object?)null, HttpStatusCode.OK, a.Type.ToString()),
            "POST /api/public/relations/reports" => (new { typeId = a.Type, summary = "Probe report on A's own page", formToken = a.Token }, HttpStatusCode.Accepted, "received"),
            "POST /api/public/relations/reports/status" => (new { code = a.Code }, HttpStatusCode.OK, "received"),
            _ => (new { code = a.Code, text = "Probe message on A's own page", formToken = a.Token }, HttpStatusCode.Accepted, (string?)null),
        };
        var reply = await CareersSupport.SendAsync(app, fx.HostA, method, endpoint.Pattern, body, address: Address, ct: ct);
        return reply.Status == expected && (needle is null || reply.Body.Contains(needle, StringComparison.Ordinal))
            ? null
            : $"expected {(int)expected} on A's own host, got {(int)reply.Status}. {Short(reply.Body)}";
    }

    /// <summary>A customer's report page opened, with a type that takes anonymous reports owned by the token user's intake; with <paramref name="report"/>, a report sent on it.</summary>
    private async Task<Material> MaterialAsync(string tenant, string host, bool report, CancellationToken ct)
    {
        var name = "Probe anonymous " + tenant + " " + Guid.NewGuid().ToString("N")[..8];
        var type = await new HrmProbe(fx, app).AnonymousCaseTypeAsync(tenant, host, name, ct);
        await using (var c = await fx.OpenAdminAsync(tenant, ct))
        {
            await RelationsSupport.EnableAsync(c, ct);
        }

        var token = await RelationsSupport.FormTokenAsync(fx.Tenancy, tenant, DateTimeOffset.UtcNow.AddSeconds(-30), ct);
        if (!report)
        {
            return new Material(type, name, token, string.Empty, Guid.Empty);
        }

        var sent = await CareersSupport.SendAsync(app, host, HttpMethod.Post, B + "/reports", new { typeId = type, summary = "Probe report of " + tenant, formToken = token }, address: Address, ct: ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        await using var db = await fx.OpenAdminAsync(tenant, ct);
        var id = await CareersSupport.ScalarAsync<Guid>(db, "select id from hrm.cases where type_id = $1", ct, type);
        return new Material(type, name, token, sent.Json.GetProperty("code").GetString()!, id);
    }

    private static string Short(string body) => body.Length > 300 ? body[..300] + "..." : body;
}
