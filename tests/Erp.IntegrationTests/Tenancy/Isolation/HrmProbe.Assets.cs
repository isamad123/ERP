using System.Text.Json;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of asset custody, resources and consumables (slice S1.72d): A's types, assets, an issue to a colleague, a resource with a booking and a consumable
/// entitlement, made through A's own API. The other customer's calls name A's ids and get "not found" or an empty answer.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool AssetRoute(string pattern) => pattern.StartsWith("/api/hrm/assets", StringComparison.Ordinal);

    private async Task<(string Path, string? Body, List<string> Markers)> AssetSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var employeeType = await Recruitment.CareersSupport.ScalarAsync<string>(c, "select employee_type from hrm.employments where id = $1", ct, a.Employment);
        const string Base = "/api/hrm/assets";
        var start = DateTimeOffset.UtcNow.AddDays(1);

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body = null)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, body is null ? null : Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return reply.Body.Length == 0 ? default : JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        string Code() => "p" + Guid.NewGuid().ToString("N")[..10];

        async Task<Guid> TypeAsync(string kind)
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/types", new { companyId = company, code = Code(), name = new { en = "Probe type", ur = "جانچ" }, kind, requiresAck = true });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> AssetAsync()
        {
            var made = await CallAsync(HttpMethod.Post, Base, new { companyId = company, assetTypeId = await TypeAsync("asset"), tag = Code(), description = "Probe laptop", serial = "SN-" + Code(), condition = "good", recoveryValue = 1000.5m });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            markers.Add(made.GetProperty("tag").GetString()!);
            return id;
        }

        async Task<Guid> IssueAsync(Guid? to = null)
        {
            var made = await CallAsync(HttpMethod.Post, $"{Base}/{await AssetAsync()}/issue", new { employmentId = to ?? a.Employment });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> ResourceAsync()
        {
            var made = await CallAsync(HttpMethod.Post, Base + "/resources", new { companyId = company, assetTypeId = await TypeAsync("resource"), code = Code(), name = new { en = "Probe room", ur = "جانچ" } });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> BookingAsync()
        {
            var made = await CallAsync(HttpMethod.Post, $"{Base}/resources/{await ResourceAsync()}/bookings", new { startsAt = start, endsAt = start.AddHours(1), purpose = "Probe" });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> EntitlementTypeAsync()
        {
            var type = await TypeAsync("consumable");
            await CallAsync(HttpMethod.Put, Base + "/entitlements", new { companyId = company, assetTypeId = type, employeeType, quantity = 2, cycleMonths = 12 });
            return type;
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "GET /api/hrm/assets/types":
                await TypeAsync("asset");
                return ($"{Base}/types?companyId={company}", null, markers);
            case "POST /api/hrm/assets/types":
                return (Base + "/types", Json(new { companyId = company, code = Code(), name = new { en = "Probe", ur = "جانچ" }, kind = "asset" }), markers);
            case "POST /api/hrm/assets/types/{id:guid}/retire":
                return ($"{Base}/types/{await TypeAsync("asset")}/retire", Json(new { }), markers);
            case "GET /api/hrm/assets":
                await IssueAsync(); // S1.89b: the answer also names who has each asset
                return ($"{Base}?companyId={company}", null, markers);
            case "POST /api/hrm/assets":
                return (Base, Json(new { companyId = company, assetTypeId = await TypeAsync("asset"), tag = Code(), condition = "new" }), markers);
            case "GET /api/hrm/assets/{id:guid}":
                return ($"{Base}/{await AssetAsync()}", null, markers);
            case "PUT /api/hrm/assets/{id:guid}":
                return ($"{Base}/{await AssetAsync()}", Json(new { description = "Probe changed", condition = "fair" }), markers);
            case "POST /api/hrm/assets/{id:guid}/retire":
                return ($"{Base}/{await AssetAsync()}/retire", Json(new { }), markers);
            case "POST /api/hrm/assets/import":
                return ($"{Base}/import?companyId={company}", Json(new[] { new { assetTypeId = await TypeAsync("asset"), tag = Code(), condition = "good" } }), markers);
            case "GET /api/hrm/assets/export":
                await AssetAsync();
                return ($"{Base}/export?companyId={company}", null, markers);
            case "GET /api/hrm/assets/migration-template":
                return (Base + "/migration-template", null, markers);
            case "GET /api/hrm/assets/link-report":
                return ($"{Base}/link-report?companyId={company}", null, markers);
            case "POST /api/hrm/assets/{id:guid}/issue":
                return ($"{Base}/{await AssetAsync()}/issue", Json(new { employmentId = a.Employment }), markers);
            case "POST /api/hrm/assets/issues/{id:guid}/return":
                return ($"{Base}/issues/{await IssueAsync()}/return", Json(new { condition = "good" }), markers);
            case "POST /api/hrm/assets/issues/{id:guid}/lost":
                return ($"{Base}/issues/{await IssueAsync()}/lost", Json(new { }), markers);
            case "GET /api/hrm/assets/employments/{id:guid}":
                await IssueAsync();
                return ($"{Base}/employments/{a.Employment}", null, markers);
            case "GET /api/hrm/assets/my":
                return (Base + "/my", null, markers);
            case "POST /api/hrm/assets/my/{id:guid}/acknowledge":
                return ($"{Base}/my/{await IssueAsync(a.Punching)}/acknowledge", Json(new { }), markers);
            case "POST /api/hrm/assets/my/{id:guid}/return-request": // S1.71c
                return ($"{Base}/my/{await IssueAsync(a.Punching)}/return-request", Json(new { note = "Probe" }), markers);
            case "GET /api/hrm/assets/resources":
                await ResourceAsync();
                return ($"{Base}/resources?companyId={company}", null, markers);
            case "POST /api/hrm/assets/resources":
                return (Base + "/resources", Json(new { companyId = company, assetTypeId = await TypeAsync("resource"), code = Code(), name = new { en = "Probe", ur = "جانچ" } }), markers);
            case "POST /api/hrm/assets/resources/{id:guid}/retire":
                return ($"{Base}/resources/{await ResourceAsync()}/retire", Json(new { }), markers);
            case "GET /api/hrm/assets/resources/{id:guid}/bookings":
                return ($"{Base}/resources/{await ResourceAsync()}/bookings", null, markers);
            case "POST /api/hrm/assets/resources/{id:guid}/bookings":
                return ($"{Base}/resources/{await ResourceAsync()}/bookings", Json(new { startsAt = start, endsAt = start.AddHours(1), purpose = "Probe" }), markers);
            case "POST /api/hrm/assets/bookings/{id:guid}/cancel":
                return ($"{Base}/bookings/{await BookingAsync()}/cancel", Json(new { }), markers);
            case "GET /api/hrm/assets/my-bookings":
                await BookingAsync();
                return (Base + "/my-bookings", null, markers);
            case "GET /api/hrm/assets/entitlements":
                await EntitlementTypeAsync();
                return ($"{Base}/entitlements?companyId={company}", null, markers);
            case "PUT /api/hrm/assets/entitlements":
                return (Base + "/entitlements", Json(new { companyId = company, assetTypeId = await TypeAsync("consumable"), employeeType, quantity = 1, cycleMonths = 6 }), markers);
            case "POST /api/hrm/assets/consumables/issue":
                return (Base + "/consumables/issue", Json(new { employmentId = a.Employment, assetTypeId = await EntitlementTypeAsync() }), markers);
            case "GET /api/hrm/assets/consumables/{employmentId:guid}":
                await EntitlementTypeAsync();
                return ($"{Base}/consumables/{a.Employment}", null, markers);
            default:
                throw new InvalidOperationException($"No probe target for asset endpoint {key}; extend HrmProbe.Assets.");
        }
    }
}
