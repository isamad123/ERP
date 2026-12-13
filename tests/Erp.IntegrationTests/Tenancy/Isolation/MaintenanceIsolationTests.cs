using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// Slice S1.63a Build item 3 (FR-KRN-TEN-11, ruling R-673): a customer whose database is in maintenance gets the same fixed 503 problem body from every
/// customer endpoint of the production host, administrators' endpoints included, with <c>Retry-After</c>, no data and no wait for the database; the other
/// customer on the same host keeps answering. Runs with the tenant-isolation suite (its display name holds no HR address, so it is in shard 4).
/// </summary>
[Collection(IsolationGroup.Name)]
[Trait("Suite", "TenantIsolation")]
public sealed partial class MaintenanceIsolationTests(IsolationFixture fx)
{
    [Fact]
    public async Task FR_KRN_TEN_11_S163a_every_customer_endpoint_answers_the_fixed_maintenance_body_and_the_other_customer_keeps_working()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = "mt" + fx.Tenancy.Suffix;
        await fx.Tenancy.ProvisionAsync(code, ct);
        await using (var cp = await fx.Tenancy.OpenControlPlaneAsync(ct))
        await using (var command = new NpgsqlCommand("""
            update cp.tenant_databases set status = 'maintenance', maintenance_reason = 'test', maintenance_since = now()
            where tenant_id = (select id from cp.tenants where code = $1)
            """, cp))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = code });
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }

        // The suite's hosts keep looked-up hosts for 30 seconds: start from fresh look-ups so the new customer is found in its maintenance state.
        ((Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory)fx.Tenancy.App.Services.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDirectory>()).Invalidate();
        var endpoints = EndpointInventory.All.Where(e => !EndpointInventory.TenantFree.Contains(e.Key) && !e.Pattern.StartsWith("/api/platform", StringComparison.Ordinal)).ToList();
        Assert.True(endpoints.Count > 400, $"only {endpoints.Count} customer endpoints");
        var failures = new List<string>();
        using var client = fx.Tenancy.Client(TenancyFixture.HostOf(code), fx.Tenancy.Token(code));
        client.Timeout = TimeSpan.FromSeconds(10); // no endpoint may wait for the customer's database
        foreach (var endpoint in endpoints)
        {
            using var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), Fill(endpoint.Pattern));
            if (endpoint.Method is "POST" or "PUT" or "PATCH")
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var title = response.Content.Headers.ContentType?.MediaType == "application/problem+json" ? JsonDocument.Parse(body).RootElement.GetProperty("title").GetString() : null;
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || title != "errors.tenant.maintenance" || response.Headers.RetryAfter?.Delta != TimeSpan.FromSeconds(300)
                || body.Contains(code, StringComparison.Ordinal))
            {
                failures.Add($"{endpoint.Key}: {(int)response.StatusCode} {title} {body[..Math.Min(body.Length, 120)]}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        // The customer next door on the same host is served as before.
        using var other = fx.Tenancy.Client(fx.HostA, fx.Tenancy.Token(fx.CodeA));
        using var ok = await other.GetAsync("/api/org/companies", ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    private static string Fill(string pattern) => RouteParameter().Replace(pattern, m => m.Groups[2].Value switch
    {
        ":guid" => Guid.NewGuid().ToString(),
        ":int" or ":long" => "1",
        _ => "x",
    });

    [GeneratedRegex(@"\{\**([A-Za-z0-9_]+)(:[a-z]+)?[^}]*\}")]
    private static partial Regex RouteParameter();
}
