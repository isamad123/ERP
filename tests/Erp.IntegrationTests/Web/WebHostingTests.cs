using System.Net;
using Erp.Host.Api;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;

namespace Erp.IntegrationTests.Web;

/// <summary>
/// The API host serves the web application (slice S1.12a, Build item 8, ruling Q2; spec 13 FR-UX-PRF-02, FR-UX-SEC-07):
/// its files and, for any other non-API path, <c>index.html</c>, so deep links work; API paths that do not exist still answer
/// 404; an unknown host gets nothing; a locked customer still gets the application (it shows the locked page itself); every
/// answer carries the security headers. The build folder is a small stand-in written by the test.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WebHostingTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Page = "<!doctype html><html><head><script type=\"module\" src=\"/assets/app-abc123.js\"></script></head><body><div id=\"root\"></div></body></html>";

    private const string ConsolePage = "<!doctype html><html><head><title>console</title><script type=\"module\" src=\"/assets/app-abc123.js\"></script></head><body><div id=\"root\"></div></body></html>";

    private const string ReportPage = "<!doctype html><html><head><title>report</title><script type=\"module\" src=\"/assets/report-abc123.js\"></script></head><body><div id=\"root\"></div></body></html>";

    private WebApplication app = null!;
    private string root = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The identity tests' customer (tests of this collection run one at a time; the locked licence is put back).
    private string A => "i" + fx.Suffix;

    public async ValueTask InitializeAsync()
    {
        await Identity.IdentityTests.ProvisionGate.WaitAsync(Ct);
        try
        {
            if (Identity.IdentityTests.provisionedFor != fx.Suffix)
            {
                await fx.ProvisionAsync(A, Ct);
                await fx.ProvisionAsync("j" + fx.Suffix, Ct);
                Identity.IdentityTests.provisionedFor = fx.Suffix;
            }
        }
        finally
        {
            Identity.IdentityTests.ProvisionGate.Release();
        }

        root = Directory.CreateTempSubdirectory("erp-web-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        await File.WriteAllTextAsync(Path.Combine(root, "index.html"), Page, Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "platform.html"), ConsolePage, Ct); // the vendor console's page (S1.17a)
        await File.WriteAllTextAsync(Path.Combine(root, "report.html"), ReportPage, Ct); // the anonymous-report page (S1.72e)
        await File.WriteAllTextAsync(Path.Combine(root, "assets", "app-abc123.js"), "console.log(1);", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "boot.js"), "document.documentElement.lang='en';", Ct);
        app = await fx.StartAppAsync(null, Ct, settings: new Dictionary<string, string?> { ["Web:Root"] = root });
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    private async Task<HttpResponseMessage> GetAsync(string host, string path)
    {
        using var client = TenancyFixture.Client(app, host);
        return await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
    }

    private static void HasSecurityHeaders(HttpResponseMessage response)
    {
        var csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task S112a_the_application_answers_its_own_paths_and_deep_links_with_strict_security_headers()
    {
        var host = TenancyFixture.HostOf(A);
        using var page = await GetAsync(host, "/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Page, await page.Content.ReadAsStringAsync(Ct));
        HasSecurityHeaders(page);
        Assert.Contains("no-cache", page.Headers.CacheControl!.ToString(), StringComparison.Ordinal);

        using var deep = await GetAsync(host, "/reset-password?token=abc");
        Assert.Equal(HttpStatusCode.OK, deep.StatusCode);
        Assert.Equal(Page, await deep.Content.ReadAsStringAsync(Ct));

        using var asset = await GetAsync(host, "/assets/app-abc123.js");
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        HasSecurityHeaders(asset);

        using var missing = await GetAsync(host, "/assets/missing-file.js");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode); // a missing file is not answered with the page
    }

    [Fact]
    public async Task FR_HRM_ERL_03_S172e_the_anonymous_report_page_is_a_page_of_its_own_never_indexed_never_cached_and_only_on_a_customer_host()
    {
        // The application's page restores a signed-in session when it loads, so the report address must never answer it, under any spelling, nor when the page is missing.
        var host = TenancyFixture.HostOf(A);
        foreach (var path in new[] { "/report", "/report/", "/report.html", "/REPORT", "/report?lang=ur", "/report/x", "/report.", "/report//", "/report%20", "/report%2Fx", "/report%DB%94" })
        {
            using var page = await GetAsync(host, path);
            Assert.True(page.StatusCode == HttpStatusCode.OK, path);
            Assert.Equal(ReportPage, await page.Content.ReadAsStringAsync(Ct));
            Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
            Assert.True(page.Headers.CacheControl!.NoStore, path);
            Assert.Contains("noindex", page.Headers.GetValues("X-Robots-Tag").Single(), StringComparison.Ordinal);
            Assert.False(page.Headers.Contains("Set-Cookie"), path);
            HasSecurityHeaders(page);
        }

        foreach (var other in new[] { "/reports", "/report-x" })
        {
            using var application = await GetAsync(host, other);
            Assert.Equal(Page, await application.Content.ReadAsStringAsync(Ct)); // only the page's own address
            Assert.False(application.Headers.Contains("X-Robots-Tag"));
        }

        foreach (var path in new[] { "/report", "/report.html" })
        {
            using var console = await GetAsync(TenancyFixture.ConsoleHost, path);
            Assert.Equal(HttpStatusCode.NotFound, console.StatusCode); // the vendor's console has no reporters
        }

        File.Delete(Path.Combine(root, "report.html"));
        using var missing = await GetAsync(host, "/report");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.DoesNotContain("app-abc123", await missing.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_GEO_02_S164a_the_page_allows_map_tiles_only_from_the_customer_s_own_tile_address()
    {
        // R-803: without cfg.map.tile_url the page fetches images from itself only; with it, that https origin and nothing else.
        Assert.Null(MapTileOrigin.Of(null));
        Assert.Null(MapTileOrigin.Of("http://tiles.example.test/{z}/{x}/{y}.png"));
        Assert.Null(MapTileOrigin.Of("https://user:pw@tiles.example.test/{z}/{x}/{y}.png"));
        Assert.Null(MapTileOrigin.Of("https://10.0.0.1/{z}/{x}/{y}.png"));
        Assert.Equal("https://tiles.example.test:8443", MapTileOrigin.Of("https://tiles.example.test:8443/{z}/{x}/{y}.png?key=abc"));

        var code = "j" + fx.Suffix;
        var host = TenancyFixture.HostOf(code);
        using (var plain = await GetAsync(host, "/"))
        {
            var csp = string.Join(" ", plain.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("img-src 'self' data:;", csp, StringComparison.Ordinal);
        }

        await using (var owner = await fx.OpenTenantAsync(code, Erp.Kernel.Infrastructure.ControlPlane.TenantLogins.Owner, Ct))
        {
            await TenancyFixture.ExecAsync(owner, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                values ($1, 'cfg.map.tile_url', 'tenant', null, '"https://tiles.example.test/{z}/{x}/{y}.png"'::jsonb, now(), $2, now(), $2)
                on conflict (setting_key, layer, scope_id) do update set value = excluded.value
                """, Ct, Guid.CreateVersion7(), Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        }

        try
        {
            using var tiles = await GetAsync(host, "/time/sites");
            var csp = string.Join(" ", tiles.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("img-src 'self' data: https://tiles.example.test;", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("tiles.example.test", csp.Replace("img-src 'self' data: https://tiles.example.test;", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
            HasSecurityHeaders(tiles);

            using var other = await GetAsync(TenancyFixture.HostOf(A), "/");
            Assert.DoesNotContain("tiles.example.test", string.Join(" ", other.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        }
        finally
        {
            await using var owner = await fx.OpenTenantAsync(code, Erp.Kernel.Infrastructure.ControlPlane.TenantLogins.Owner, Ct);
            await TenancyFixture.ExecAsync(owner, "delete from cfg.setting_values where setting_key = 'cfg.map.tile_url' and layer = 'tenant'", Ct);
        }
    }

    [Fact]
    public async Task S112a_api_paths_are_never_answered_by_the_application_and_keep_their_answers()
    {
        var host = TenancyFixture.HostOf(A);
        using var unknownApi = await GetAsync(host, "/api/no/such/thing");
        Assert.Equal(HttpStatusCode.NotFound, unknownApi.StatusCode);
        Assert.Empty(await unknownApi.Content.ReadAsStringAsync(Ct));
        HasSecurityHeaders(unknownApi);

        using var health = await GetAsync(host, "/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var anonymous = await GetAsync(host, "/api/kernel/capabilities");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task S112a_an_unknown_host_gets_nothing_and_a_locked_customer_still_gets_the_application()
    {
        using var unknown = await GetAsync("nobody-" + fx.Suffix + ".example.test", "/");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.DoesNotContain("<html", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        await fx.SetDaysAfterEndAsync(A, 60, Ct); // Locked
        try
        {
            using var page = await GetAsync(TenancyFixture.HostOf(A), "/settings/licence");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal(Page, await page.Content.ReadAsStringAsync(Ct));
        }
        finally
        {
            await fx.SetDaysAfterEndAsync(A, null, Ct);
        }
    }

    [Fact]
    public async Task S112a_without_a_web_root_the_host_serves_the_api_only()
    {
        Assert.Null(WebHosting.Root(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()));
        var apiOnly = await fx.StartAppAsync(null, Ct);
        try
        {
            using var client = TenancyFixture.Client(apiOnly, TenancyFixture.HostOf(A));
            using var page = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
            HasSecurityHeaders(page);
        }
        finally
        {
            await apiOnly.DisposeAsync();
        }
    }

    [Fact]
    public async Task FR_ADM_PLT_10_S117a_each_page_answers_only_on_its_own_hosts()
    {
        var customer = TenancyFixture.HostOf(A);
        var console = TenancyFixture.ConsoleHost;

        // The console host: the console's page for every web path, never the customer application's page or its API.
        foreach (var path in new[] { "/", "/users", "/activate" })
        {
            using var page = await GetAsync(console, path);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal(ConsolePage, await page.Content.ReadAsStringAsync(Ct));
            HasSecurityHeaders(page);
        }

        using (var customerPage = await GetAsync(console, "/index.html"))
        {
            Assert.Equal(HttpStatusCode.NotFound, customerPage.StatusCode);
        }

        using (var customerApi = await GetAsync(console, "/api/kernel/capabilities"))
        {
            Assert.Equal(HttpStatusCode.NotFound, customerApi.StatusCode);
        }

        // A customer's host: never the console's page, even by its file name; its own page as before.
        using (var consolePage = await GetAsync(customer, "/platform.html"))
        {
            Assert.Equal(HttpStatusCode.NotFound, consolePage.StatusCode);
            Assert.DoesNotContain("console", await consolePage.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var own = await GetAsync(customer, "/users");
        Assert.Equal(Page, await own.Content.ReadAsStringAsync(Ct));
    }
}
