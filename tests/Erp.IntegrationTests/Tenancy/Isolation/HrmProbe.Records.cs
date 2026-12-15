using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the employee-record and position routes of slice S1.73a instalment 2 (FR-HRM-POS-07, EMP-14, EMP-13, EMP-12, POS-05): A's job, ID card, bulk
/// update and restructure, made through A's API where the route needs one; the other customer's calls name A's ids and must never reach them (404 or refusal, nothing of
/// A's in the answer). Every route of the part is listed here so the suite never meets an unprobed endpoint.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool RecordRoute(string pattern) =>
        pattern == "/api/hrm/jobs" || pattern.StartsWith("/api/hrm/jobs/", StringComparison.Ordinal);

    private async Task<(string Path, string? Body, List<string> Markers)> RecordSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        var company = a.Org.Company;

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<Guid> JobAsync()
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/jobs", new
            {
                companyId = company,
                jobCode = "PJ" + Guid.NewGuid().ToString("N")[..10],
                title = "Probe job",
                description = "Probe description",
                competencies = new[] { new { code = "probe", level = "basic" } },
                validFrom = "2020-01-01",
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "POST /api/hrm/jobs":
                return ("/api/hrm/jobs", Json(new { companyId = company, jobCode = "PN" + Guid.NewGuid().ToString("N")[..10], title = "Probe job" }), markers);
            case "POST /api/hrm/jobs/{id:guid}/versions":
                return ($"/api/hrm/jobs/{await JobAsync()}/versions", Json(new { effectiveDate = "2024-01-01", expectedVersionNo = 1, title = "Probe job v2" }), markers);
            case "POST /api/hrm/jobs/{id:guid}/status":
                return ($"/api/hrm/jobs/{await JobAsync()}/status", Json(new { status = "retired", rowVersion = 1 }), markers);
            case "GET /api/hrm/jobs/{id:guid}/description":
            case "GET /api/hrm/jobs/{id:guid}/positions":
                return (endpoint.Pattern.Replace("{id:guid}", (await JobAsync()).ToString(), StringComparison.Ordinal), null, markers);
            default:
                throw new InvalidOperationException($"No probe material for record endpoint {key}; extend HrmProbe.Records.");
        }
    }
}
