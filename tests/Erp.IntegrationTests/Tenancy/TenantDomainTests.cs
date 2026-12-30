using System.Net;
using Erp.IntegrationTests.Access;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Notifications.Email;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// Slice S1.74a-r1 (FR-KRN-TEN-08, ruling R-1254): custom domains are served only after an HTTP check proves they reach this installation, a pending or removed
/// domain is never resolved to the customer, the anonymous check answers only a pending token and names no customer; and the operator's sender name and
/// reply-to reach the mail server the customer's e-mails use.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TenantDomainTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FR_KRN_TEN_08_a_custom_domain_is_served_only_after_its_check_and_never_again_once_removed()
    {
        var h = await AccessHarness.ForAsync(fx);
        var host = "people-" + Guid.NewGuid().ToString("N")[..8] + ".custom.test";

        // The check fetches the address through the test server, as the operator's DNS and proxy would route it here.
        var domains = new TenantDomains(fx.Options, fx.Clock, async (uri, ct) =>
        {
            using var client = TenancyFixture.Client(h.App, uri.Host, null);
            using var response = await client.GetAsync(new Uri(uri.PathAndQuery, UriKind.Relative), ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
        });
        var pending = await domains.AddAsync(fx.Admin, h.Code, host, Ct);
        Assert.Equal(TenantDomains.CheckAddress(host, pending.Token).ToString(), pending.CheckAddress);
        TenancyFixture.ForgetCachedHosts(h.App);

        // Pending: not the customer's, and the check answers only its own token, as plain text with nothing of the customer.
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(h, host, "/api/kernel/branding")).Status);
        var check = await GetAsync(h, host, "/.well-known/erp-domain/" + pending.Token);
        Assert.Equal(HttpStatusCode.OK, check.Status);
        Assert.Equal(pending.Token, check.Body);
        Assert.DoesNotContain(h.Code, check.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(h, host, "/.well-known/erp-domain/" + new string('a', 48))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(h, TenancyFixture.HostOf(h.Code), "/.well-known/erp-domain/not-a-token")).Status);

        // A check that answers something else leaves it pending.
        var wrong = new TenantDomains(fx.Options, fx.Clock, (_, _) => Task.FromResult<string?>("another"));
        Assert.False(await wrong.VerifyAsync(fx.Admin, h.Code, host, Ct));
        Assert.Equal(TenantDomains.Pending, (await domains.ListAsync(h.Code, Ct)).Single(d => d.Host == host).State);

        // Verified: served from now on, and the token no longer answers.
        Assert.True(await domains.VerifyAsync(fx.Admin, h.Code, host, Ct));
        TenancyFixture.ForgetCachedHosts(h.App);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(h, host, "/api/kernel/branding")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(h, host, "/.well-known/erp-domain/" + pending.Token)).Status);
        Assert.NotNull((await domains.ListAsync(h.Code, Ct)).Single(d => d.Host == host).VerifiedAt);

        // The primary host is never removed; the custom one is, and is never served or added again.
        var primary = (await domains.ListAsync(h.Code, Ct)).Single(d => d.IsPrimary).Host;
        Assert.Contains("primary", (await Assert.ThrowsAsync<InvalidOperationException>(() => domains.RemoveAsync(fx.Admin, h.Code, primary, Ct))).Message, StringComparison.Ordinal);
        await domains.RemoveAsync(fx.Admin, h.Code, host, Ct);
        TenancyFixture.ForgetCachedHosts(h.App);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(h, host, "/api/kernel/branding")).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => domains.AddAsync(fx.Admin, h.Code, host, Ct));
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        Assert.Equal(3, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action in ('tenant.domain_add', 'tenant.domain_remove') and details ->> 'host' = $1 or (action = 'tenant.domain_verify' and details ->> 'host' = $1 and (details ->> 'verified')::boolean)", Ct, host));
    }

    [Fact]
    public async Task FR_KRN_TEN_08_a_served_domain_becomes_the_first_one_for_links_and_the_company_code()
    {
        var h = await AccessHarness.ForAsync(fx);
        var host = "first-" + Guid.NewGuid().ToString("N")[..8] + ".custom.test";
        string? token = null;
        var domains = new TenantDomains(fx.Options, fx.Clock, (_, _) => Task.FromResult(token));
        var lookup = new TenantEndpointLookup(fx.Options);
        var before = (await domains.ListAsync(h.Code, Ct)).Single(d => d.IsPrimary).Host;

        // Only a domain of this customer that is served.
        await Assert.ThrowsAsync<InvalidOperationException>(() => domains.MakeFirstAsync(fx.Admin, h.Code, host, Ct));
        token = (await domains.AddAsync(fx.Admin, h.Code, host, Ct)).Token;
        await Assert.ThrowsAsync<InvalidOperationException>(() => domains.MakeFirstAsync(fx.Admin, h.Code, host, Ct));
        Assert.True(await domains.VerifyAsync(fx.Admin, h.Code, host, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => domains.MakeFirstAsync(fx.Admin, h.Code, before, Ct));
        Assert.Equal(before, await TenantHosts.PrimaryAsync(fx.Options, h.Code, Ct));

        try
        {
            Assert.Equal(before, await domains.MakeFirstAsync(fx.Admin, h.Code, host, Ct));
            Assert.Equal(host, await TenantHosts.PrimaryAsync(fx.Options, h.Code, Ct));
            Assert.Equal(host, await lookup.HostOfAsync(h.Code, Ct));
            Assert.Equal(host, (await domains.ListAsync(h.Code, Ct)).Single(d => d.IsPrimary).Host);

            // Both are served; the first one is protected, whichever it is.
            TenancyFixture.ForgetCachedHosts(h.App);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(h, before, "/api/kernel/branding")).Status);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(h, host, "/api/kernel/branding")).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => domains.RemoveAsync(fx.Admin, h.Code, host, Ct));
        }
        finally
        {
            await domains.MakeFirstAsync(fx.Admin, h.Code, before, Ct); // the customer is shared by other tests
        }

        await domains.RemoveAsync(fx.Admin, h.Code, host, Ct);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.domain_make_first' and details ->> 'host' = $1 and details ->> 'before' = $2", Ct, host, before));
    }

    [Fact]
    public async Task FR_KRN_TEN_08_the_operators_sender_name_and_reply_to_reach_the_mail_server_unless_the_customer_set_their_own()
    {
        var h = await AccessHarness.ForAsync(fx);
        var setup = new MailSetup(fx.Options, fx.Secrets, fx.Clock, fx.Migrations);
        await setup.SetSenderAsync(h.Code, "hr@acme.example.test", "operator@vendor.test", Ct, "Acme People", "help@acme.example.test");
        Assert.Throws<ArgumentException>(() => setup.SetSenderAsync(h.Code, "hr@acme.example.test", "operator@vendor.test", Ct, "Line\nbreak").GetAwaiter().GetResult());
        var resolver = new MailServerResolver(MailOptions.None with { SmtpHost = "relay.vendor.test", FromAddress = "no-reply@vendor.test" }, fx.Secrets);
        await using var owner = await fx.OpenTenantAsync(h.Code, TenantLogins.Owner, Ct);
        var server = await resolver.ResolveAsync(owner, h.Code, Ct);
        Assert.NotNull(server);
        Assert.Equal("hr@acme.example.test", server.FromAddress);
        Assert.Equal("Acme People", server.FromName);
        Assert.Equal("help@acme.example.test", server.ReplyTo);
        await setup.ClearAsync(h.Code, "operator@vendor.test", Ct);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(AccessHarness h, string host, string path)
    {
        using var client = TenancyFixture.Client(h.App, host, null);
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
