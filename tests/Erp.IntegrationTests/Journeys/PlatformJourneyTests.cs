using System.Net;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.IntegrationTests.Journeys;

/// <summary>
/// Release 1.0 end-to-end journey 9 (e2e plan phase 3): a vendor provisioning person creates two customers in the console; each customer's first administrator receives the
/// e-mailed link, activates and signs in on the customer's own host and sees their own customer's identity; a token of one customer is refused by the other; the console
/// answers only on the console host and customer endpoints not there (D-02, FR-ADM-PLT-02, FR-ADM-PLT-11, FR-KRN-TEN-01..03). Real hosts, real control plane, real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformJourneyTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartOperationsAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    private object Body(string code)
    {
        var r = fx.Request(code, ["hrm"]);
        return new
        {
            code, name = r.Name, legalName = r.LegalName, regionCode = r.RegionCode, countryCode = "PK", currencyCode = "PKR", sizeProfile = "sme", cluster = fx.ClusterName,
            hosts = r.Hosts, adminEmail = r.AdminEmail, adminName = r.AdminDisplayName, signedEntitlementJson = r.SignedEntitlementJson,
        };
    }

    private async Task CreateAsync(string code, PlatformPerson person, CancellationToken ct)
    {
        fx.Track(code);
        var started = await h.PostConsoleAsync("/api/platform/customers", Body(code), person.AccessToken, ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        while (true)
        {
            var state = await h.GetConsoleAsync($"/api/platform/customers/{code}/provisioning", person.AccessToken, ct);
            var status = state.Json.GetProperty("status").GetString();
            if (status != "running")
            {
                Assert.True(status == "succeeded", state.Body);
                return;
            }

            await Task.Delay(300, ct);
        }
    }

    private async Task<string> ActivateFirstAdminAsync(string code, CancellationToken ct)
    {
        var mail = Assert.Single(h.Mail.To("admin@" + code + ".example.test"));
        var marker = "token=";
        var text = mail.TextBody ?? string.Empty;
        var start = text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var token = Uri.UnescapeDataString(new string(text[start..].TakeWhile(c => !char.IsWhiteSpace(c) && c != '&').ToArray()));
        var host = TenancyFixture.HostOf(code);
        var activated = await h.PostAsync(host, "/api/iam/auth/activate", new { token, newPassword = PlatformHarness.Password }, ct: ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
        var access = activated.Json.GetProperty("accessToken").GetString()!;
        var me = await h.GetAsync(host, "/api/kernel/me", access, ct);
        for (var i = 0; i < 20 && me.Status != HttpStatusCode.OK; i++)
        {
            await Task.Delay(1000, ct); // E2E-F6: the harness clock runs a few seconds ahead of the wall clock the API checks a token's start time against, so a new token is "not valid before" until real time catches up (a test artifact: production has one clock)
            me = await h.GetAsync(host, "/api/kernel/me", access, ct);
        }

        Assert.True(me.Status == HttpStatusCode.OK, me.Status + " " + me.Body + " | activation: " + activated.Body[..Math.Min(200, activated.Body.Length)]);
        return access;
    }

    [Fact]
    public async Task J9_FR_ADM_PLT_02_FR_ADM_PLT_11_FR_KRN_TEN_01_D02_two_customers_are_created_in_the_console_and_each_first_administrator_lives_only_in_their_own_customer()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var a = "j" + Guid.NewGuid().ToString("N")[..8];
        var b = "j" + Guid.NewGuid().ToString("N")[..8];
        await CreateAsync(a, person, ct);
        await CreateAsync(b, person, ct);

        // Each first administrator activates from their own e-mail and is signed in on their own customer's host.
        var tokenA = await ActivateFirstAdminAsync(a, ct);
        var tokenB = await ActivateFirstAdminAsync(b, ct);
        var hostA = TenancyFixture.HostOf(a);
        var hostB = TenancyFixture.HostOf(b);

        // A token of one customer is refused by the other (the tenant is resolved from the host and the token, never from input).
        Assert.NotEqual(HttpStatusCode.OK, (await h.GetAsync(hostB, "/api/kernel/me", tokenA, ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await h.GetAsync(hostA, "/api/kernel/me", tokenB, ct)).Status);

        // The console answers only on its own host; a customer host does not serve it and the console host does not serve customer data.
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(hostA, "/api/platform/customers", person.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(TenancyFixture.ConsoleHost, "/api/kernel/me", tokenA, ct)).Status);

        // The console lists both customers as active and its audit holds the starts by this person.
        var list = await h.GetConsoleAsync($"/api/platform/customers?q=j", person.AccessToken, ct);
        var rows = list.Json.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal("active", rows.Single(r => r.GetProperty("code").GetString() == a).GetProperty("status").GetString());
        Assert.Equal("active", rows.Single(r => r.GetProperty("code").GetString() == b).GetProperty("status").GetString());
        var audit = (await h.AuditOfAsync(person.Id, ct)).Select(x => x.Action).ToList();
        Assert.Equal(2, audit.Count(x => x == "platform.provision.start"));

        // A person without the provisioning role cannot create a customer (permission on every endpoint).
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync("/api/platform/customers", Body("j" + Guid.NewGuid().ToString("N")[..8]), licensing.AccessToken, ct)).Status);
    }
}
