using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Api.Platform;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.65b Build items 6 and 11 (R-622, R-850): the public company-code lookup of the phone's setup. It answers only on the vendor's control-plane host names,
/// gives an active customer's primary host name and nothing else, gives one identical answer (same status, same bytes) for an unknown, a suspended and a malformed
/// code, and is limited per caller address and for the whole host.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TenantEndpointLookupTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Suspended => "tes" + fx.Suffix;

    private async Task<WebApplication> StartAsync(TestClock clock, int perAddress, int global) =>
        await fx.StartAppAsync(null, Ct, services =>
        {
            services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
            services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(clock);
            services.AddTransient<IStartupFilter, TestRemoteAddressFilter>();
        }, settings: new Dictionary<string, string?>
        {
            ["Platform:EndpointLookup:PerAddressPerMinute"] = perAddress.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Platform:EndpointLookup:PerMinute"] = global.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> GetAsync(WebApplication app, string host, string query, string address = "203.0.113.7")
    {
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://" + host);
        using var request = new HttpRequestMessage(HttpMethod.Get, TenantEndpointEndpoints.Route + query);
        request.Headers.Add("X-Test-Remote-Address", address);
        var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-01")]
    [Trait("Requirement", "FR-HRM-MSEC-01")]
    public async Task S165b_R_850_a_code_gives_only_the_active_customers_host_and_unknown_suspended_and_malformed_codes_one_identical_answer()
    {
        await fx.ProvisionAsync(Suspended, Ct);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.tenants set status = 'suspended' where code = $1", Ct, Suspended);
        }

        var clock = new TestClock();
        await using var app = await StartAsync(clock, perAddress: 100, global: 1000);

        var found = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA.ToUpperInvariant());
        Assert.Equal(HttpStatusCode.OK, found.Status);
        Assert.Equal("{\"host\":\"" + TenancyFixture.HostOf(fx.CodeA) + "\"}", found.Body); // the host and nothing else
        Assert.Equal("no-store", found.Response.Headers.CacheControl?.ToString());

        var unknown = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=zq" + fx.Suffix + "nobody");
        var suspended = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + Suspended);
        var malformed = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + Uri.EscapeDataString("a'; select 1 --"));
        var missing = await GetAsync(app, TenancyFixture.ConsoleHost, string.Empty);
        foreach (var answer in new[] { unknown, suspended, malformed, missing })
        {
            Assert.Equal(HttpStatusCode.NotFound, answer.Status);
            Assert.Equal(TenantEndpointEndpoints.NotFoundBody, answer.Body);
            Assert.Equal(unknown.Response.Content.Headers.ContentType?.ToString(), answer.Response.Content.Headers.ContentType?.ToString());
        }

        // A customer's own host never answers the lookup (a platform endpoint is a path that does not exist there), nor does an unknown host.
        foreach (var host in new[] { TenancyFixture.HostOf(fx.CodeA), "nobody.erp.test" })
        {
            var refused = await GetAsync(app, host, "?code=" + fx.CodeA);
            Assert.Equal(HttpStatusCode.NotFound, refused.Status);
            Assert.DoesNotContain(TenancyFixture.HostOf(fx.CodeA), refused.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-01")]
    [Trait("Requirement", "FR-HRM-MOB-01")]
    public async Task S165b_R_850_the_lookup_is_limited_per_address_and_for_the_whole_host_and_opens_again_in_the_next_minute()
    {
        var clock = new TestClock();
        clock.Advance(TimeSpan.FromSeconds(60 - clock.UtcNow.Second)); // the start of a minute, so the window does not turn during the test
        await using var app = await StartAsync(clock, perAddress: 3, global: 5);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "198.51.100.1")).Status);
        }

        var limited = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "198.51.100.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Contains("\"title\":\"errors.api.rate_limited\"", limited.Body, StringComparison.Ordinal);
        Assert.Contains("\"limit\":\"address\"", limited.Body, StringComparison.Ordinal);
        Assert.Equal("60", limited.Response.Headers.RetryAfter?.ToString());
        Assert.DoesNotContain(TenancyFixture.HostOf(fx.CodeA), limited.Body, StringComparison.Ordinal);

        // An unknown code counts the same as a known one: probing for codes uses up the same allowance.
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=zz" + fx.Suffix, "198.51.100.2")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "198.51.100.2")).Status);

        // Five calls answered on this host this minute: the next address is refused by the global limit.
        var global = await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "198.51.100.3");
        Assert.Equal(HttpStatusCode.TooManyRequests, global.Status);
        Assert.Contains("\"limit\":\"global\"", global.Body, StringComparison.Ordinal);

        // Addresses of one IPv6 /64 share one allowance.
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "2001:db8:1:2::" + i)).Status);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "2001:db8:1:2:ffff::9")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, TenancyFixture.ConsoleHost, "?code=" + fx.CodeA, "198.51.100.1")).Status); // the first address again, in a new minute
    }
}
