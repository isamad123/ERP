using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Erp.Kernel.Application.Itg;

/// <summary>
/// The pure rules of webhooks (slice S1.74b, FR-KRN-INT-02, R-1519): which addresses may receive, the signature of a delivery, the waits between tries and when an
/// endpoint is switched off. No clock, no network: the sender and the service call these.
/// </summary>
public static class WebhookRules
{
    /// <summary>The waits before each retry: 1, 5 and 30 minutes, then 2 and 6 hours; after the sixth failed try the delivery is dead (the dead-letter queue).</summary>
    public static IReadOnlyList<TimeSpan> RetryWaits { get; } =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6)];

    public static int MaxAttempts => RetryWaits.Count + 1;

    /// <summary>Dead deliveries in a row after which an endpoint is switched off until a person switches it on again.</summary>
    public const int DisableAfterDeadDeliveries = 10;

    public const int MaxEvents = 50;

    public const int MaxNameLength = 100;

    /// <summary>The wait before the next try after <paramref name="attemptsMade"/> tries failed, or null when the delivery is dead.</summary>
    public static TimeSpan? NextWait(int attemptsMade) => attemptsMade >= 1 && attemptsMade <= RetryWaits.Count ? RetryWaits[attemptsMade - 1] : null;

    /// <summary>
    /// An endpoint address: https, a host name or public address, no user name or password, no fragment, a port from 1 to 65535. A host that names a private,
    /// loopback or link-local address, or <c>localhost</c>, is refused here; the sender checks again after the name is resolved.
    /// </summary>
    public static bool IsAcceptableUrl(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2000 || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0 || parsed.IsDefaultPort is false && parsed.Port is < 1 or > 65535)
        {
            return false;
        }

        var host = parsed.DnsSafeHost;
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var literal) && !IsPublic(literal))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>True for an address on the public internet: not loopback, private, link-local, multicast, unspecified, carrier-grade NAT or documentation space.</summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
        {
            return false;
        }

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] >= 224
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 169 && b[1] == 254
                || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] == 192 && b[1] == 0 && b[2] == 0
                || b[0] == 192 && b[1] == 0 && b[2] == 2
                || b[0] == 198 && b[1] is 18 or 19
                || b[0] == 198 && b[1] == 51 && b[2] == 100
                || b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC || b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8);
        }

        return false;
    }

    /// <summary>The signature of a delivery: lower-case hex of HMAC-SHA-256 over <c>{unix seconds}.{body}</c>, with the prefix <c>v1=</c>.</summary>
    public static string Sign(string secret, long unixSeconds, string body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(body);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(unixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + body));
        return "v1=" + Convert.ToHexStringLower(mac);
    }

    /// <summary>A receiver's check (also used by tests): the signature matches and the time is within <paramref name="tolerance"/> of <paramref name="now"/>.</summary>
    public static bool Verify(string secret, long unixSeconds, string body, string signature, DateTimeOffset now, TimeSpan tolerance) =>
        Math.Abs(now.ToUnixTimeSeconds() - unixSeconds) <= tolerance.TotalSeconds
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(secret, unixSeconds, body)), Encoding.UTF8.GetBytes(signature ?? string.Empty));

    /// <summary>A new signing secret: 32 random bytes in URL-safe base64, shown once.</summary>
    public static string NewSecret() => "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>The state after a failed try: dead when the waits are used up, else pending with the next time.</summary>
    public static (string Status, DateTimeOffset? Next) AfterFailure(int attemptsMade, DateTimeOffset now) =>
        NextWait(attemptsMade) is { } wait ? ("pending", now + wait) : ("dead", null);
}
