using System.Net;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.UnitTests.ControlPlane;

/// <summary>Slice S1.65b Build item 6 (R-850): the pure rules of the public company-code lookup.</summary>
public sealed class TenantEndpointRulesTests
{
    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-01")]
    [InlineData("acme", "acme")]
    [InlineData("  ACME7 ", "acme7")]
    [InlineData("a", null)]
    [InlineData("7acme", null)]
    [InlineData("acme-uat", null)]
    [InlineData("ac me", null)]
    [InlineData("acme%", null)]
    [InlineData("abcdefghijabcdefghijabcdefghijx", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void S165b_a_code_is_looked_up_only_in_the_shape_customer_codes_have(string? input, string? expected) =>
        Assert.Equal(expected, TenantEndpointRules.Normalize(input));

    [Theory]
    [Trait("Requirement", "FR-HRM-MOB-01")]
    [InlineData("active", "ready", "acme.erp.example", "acme.erp.example")]
    [InlineData("active", "migrating", "acme.erp.example", "acme.erp.example")]
    [InlineData("active", "maintenance", "acme.erp.example", "acme.erp.example")]
    [InlineData("suspended", "ready", "acme.erp.example", null)]
    [InlineData("provisioning", "creating", "acme.erp.example", null)]
    [InlineData("offboarding", "ready", "acme.erp.example", null)]
    [InlineData("deleted", "ready", "acme.erp.example", null)]
    [InlineData("active", "creating", "acme.erp.example", null)]
    [InlineData("active", null, "acme.erp.example", null)]
    [InlineData("active", "ready", null, null)]
    [InlineData(null, null, null, null)]
    public void S165b_only_an_active_customer_in_service_with_a_primary_host_answers(string? tenant, string? database, string? host, string? expected) =>
        Assert.Equal(expected, TenantEndpointRules.Answer(tenant, database, host));

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-01")]
    public void S165b_ipv6_callers_are_counted_by_their_64_network_and_ipv4_mapped_addresses_as_ipv4()
    {
        Assert.Equal("2001:db8:1:2::/64", TenantEndpointRules.AddressKey(IPAddress.Parse("2001:db8:1:2:abcd::1")));
        Assert.Equal(TenantEndpointRules.AddressKey(IPAddress.Parse("2001:db8:1:2::9")), TenantEndpointRules.AddressKey(IPAddress.Parse("2001:db8:1:2:ffff::")));
        Assert.Equal("192.0.2.4", TenantEndpointRules.AddressKey(IPAddress.Parse("::ffff:192.0.2.4")));
        Assert.Null(TenantEndpointRules.AddressKey(null));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-01")]
    public void S165b_the_counters_refuse_per_address_then_globally_and_reset_each_minute()
    {
        var counters = new TenantEndpointRateCounters();
        var t = new DateTimeOffset(2026, 12, 14, 8, 0, 10, TimeSpan.Zero);
        Assert.True(counters.TryAcquire("a", 2, 3, t).Allowed);
        Assert.True(counters.TryAcquire("a", 2, 3, t).Allowed);
        var address = counters.TryAcquire("a", 2, 3, t);
        Assert.Equal(("address", 50), (address.Limit, address.RetryAfterSeconds));
        Assert.True(counters.TryAcquire(null, 2, 3, t).Allowed);
        Assert.Equal("global", counters.TryAcquire("b", 2, 3, t).Limit);
        Assert.True(counters.TryAcquire("a", 2, 3, t.AddMinutes(1)).Allowed);
    }
}
