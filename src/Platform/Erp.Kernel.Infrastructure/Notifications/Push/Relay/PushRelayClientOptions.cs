using Microsoft.Extensions.Configuration;

namespace Erp.Kernel.Infrastructure.Notifications.Push.Relay;

/// <summary>
/// Settings of an on-premises installation that sends push through the vendor's relay (slice S1.77b item 7; R-1090): <c>Push:Provider</c> = <c>relay</c> and the
/// two settings below, both required, neither with a default (NFR-21: product code names no outside address). <c>Push:Relay:BaseAddress</c> is the relay's https
/// address (host only: the signature covers the path the relay sees, so no path prefix; no query); <c>Push:Relay:KeyRef</c> is the secret-store reference under which this installation's signing key is kept (the key never appears
/// in a setting, a log or the repository; two more entries <c>&lt;ref&gt;.next</c> and <c>&lt;ref&gt;.status</c> hold a key being rotated in and the relay state).
/// </summary>
public sealed record PushRelayClientOptions(Uri BaseAddress, string KeyRef)
{
    public const string ProviderCode = "relay";

    /// <summary>The adapter's settings, or null when one is missing or the address is not an absolute https address without a query.</summary>
    public static PushRelayClientOptions? From(string? baseAddress, string? keyRef) =>
        Uri.TryCreate(baseAddress?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath == "/"
            && !string.IsNullOrWhiteSpace(keyRef)
            ? new PushRelayClientOptions(new Uri(uri.GetLeftPart(UriPartial.Authority) + "/"), keyRef.Trim())
            : null;

    /// <summary>The settings from a host's configuration (<c>Push:Relay:*</c>), or null.</summary>
    public static PushRelayClientOptions? From(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return From(config["Push:Relay:BaseAddress"], config["Push:Relay:KeyRef"]);
    }

    /// <summary>The breaker key of this relay (one breaker per relay, S1.53b).</summary>
    public string BreakerKey => "push-relay:" + BaseAddress.Host.ToLowerInvariant();

    public string NextRef => KeyRef + ".next";

    public string StatusRef => KeyRef + ".status";
}
