using System.Net;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Domain.Notifications;
using Erp.Kernel.Infrastructure.Notifications;

namespace Erp.UnitTests.Itg;

/// <summary>Webhooks (slice S1.74b, FR-KRN-INT-02, R-1519): the pure rules and the catalogue floor.</summary>
public sealed class WebhookUnitTests
{
    [Theory]
    [InlineData("https://example.org/hook", true)]
    [InlineData("https://hooks.example.org:8443/a/b?x=1", true)]
    [InlineData("http://example.org/hook", false)]
    [InlineData("https://user:pw@example.org/hook", false)]
    [InlineData("https://localhost/hook", false)]
    [InlineData("https://127.0.0.1/hook", false)]
    [InlineData("https://10.1.2.3/hook", false)]
    [InlineData("https://172.16.0.1/hook", false)]
    [InlineData("https://192.168.1.1/hook", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    [InlineData("https://100.64.0.1/hook", false)]
    [InlineData("https://[::1]/hook", false)]
    [InlineData("https://[fd00::1]/hook", false)]
    [InlineData("https://[::ffff:10.0.0.1]/hook", false)]
    [InlineData("https://printer.local/hook", false)]
    [InlineData("https://example.org/hook#frag", false)]
    [InlineData("", false)]
    public void FR_KRN_INT_02_only_a_public_https_address_is_accepted(string url, bool expected) =>
        Assert.Equal(expected, WebhookRules.IsAcceptableUrl(url, out _));

    [Fact]
    public void FR_KRN_INT_02_public_addresses_are_public_and_private_ones_are_not()
    {
        Assert.True(WebhookRules.IsPublic(IPAddress.Parse("93.184.216.34")));
        Assert.True(WebhookRules.IsPublic(IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946")));
        Assert.False(WebhookRules.IsPublic(IPAddress.Parse("0.0.0.0")));
        Assert.False(WebhookRules.IsPublic(IPAddress.Parse("224.0.0.1")));
        Assert.False(WebhookRules.IsPublic(IPAddress.Parse("fe80::1")));
        Assert.False(WebhookRules.IsPublic(IPAddress.Parse("::ffff:127.0.0.1")));
    }

    [Fact]
    public void FR_KRN_INT_02_the_signature_covers_time_and_body_and_a_changed_byte_or_a_stale_time_fails()
    {
        var now = DateTimeOffset.Parse("2027-01-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var stamp = now.ToUnixTimeSeconds();
        var signature = WebhookRules.Sign("whsec_x", stamp, """{"event":"a"}""");
        Assert.StartsWith("v1=", signature, StringComparison.Ordinal);
        Assert.True(WebhookRules.Verify("whsec_x", stamp, """{"event":"a"}""", signature, now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookRules.Verify("whsec_x", stamp, """{"event":"b"}""", signature, now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookRules.Verify("whsec_y", stamp, """{"event":"a"}""", signature, now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookRules.Verify("whsec_x", stamp, """{"event":"a"}""", signature, now.AddMinutes(6), TimeSpan.FromMinutes(5)));
        Assert.NotEqual(WebhookRules.NewSecret(), WebhookRules.NewSecret());
    }

    [Fact]
    public void FR_KRN_INT_02_a_failed_delivery_waits_1_5_30_minutes_2_and_6_hours_and_then_is_dead()
    {
        var now = DateTimeOffset.Parse("2027-01-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var waits = Enumerable.Range(1, 5).Select(n => WebhookRules.AfterFailure(n, now)).ToList();
        Assert.All(waits, w => Assert.Equal("pending", w.Status));
        Assert.Equal([1.0, 5.0, 30.0, 120.0, 360.0], waits.Select(w => (w.Next!.Value - now).TotalMinutes));
        Assert.Equal(("dead", (DateTimeOffset?)null), WebhookRules.AfterFailure(6, now));
        Assert.Equal(6, WebhookRules.MaxAttempts);
    }

    private static NotificationEventSpec Spec(string fieldClass, bool webhook, bool direct = false) => new(
        "test.event", "test", direct ? string.Empty : "test.src", new Dictionary<string, string>(), "system", false, new Dictionary<string, IReadOnlyList<string>>(), true,
        "link", null, null, null, [new NotificationField("amount", "number", fieldClass)], new Dictionary<string, IReadOnlyList<string>>(),
        new NotificationAudienceSpec(["recipients"], [], null),
        new Dictionary<string, NotificationTextSpec> { ["en"] = new("Title", "Body"), ["ur"] = new("عنوان", "متن") }, direct, false, webhook);

    [Fact]
    public void FR_KRN_INT_02_R_1519_a_webhook_event_with_a_field_above_the_general_class_is_refused_by_the_catalogue()
    {
        Assert.Empty(NotificationCatalog.Check(Spec("general", webhook: true)));
        Assert.NotEmpty(NotificationCatalog.Check(Spec("salary", webhook: true)));
        Assert.NotEmpty(NotificationCatalog.Check(Spec("personal", webhook: true)));
        Assert.NotEmpty(NotificationCatalog.Check(Spec("restricted", webhook: true)));
        Assert.DoesNotContain("webhook", string.Concat(NotificationCatalog.Check(Spec("salary", webhook: false))), StringComparison.Ordinal);
    }

    [Fact]
    public void FR_KRN_INT_02_R_1519_every_shipped_webhook_event_declares_only_general_fields()
    {
        var shipped = new NotificationCatalog(Array.Empty<NotificationManifestSource>()).All.Where(s => s.Webhook).ToList();
        Assert.NotEmpty(shipped);
        Assert.All(shipped, s => Assert.All(s.Fields, f => Assert.Equal("general", f.FieldClass)));
    }
}
