using System.Net;
using System.Net.Sockets;
using Erp.Kernel.Domain.Sync;

namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>
/// The public tenant-endpoint lookup of the phone's setup (slice S1.65b Build item 6, R-622, R-850): a company code gives the customer's host name and nothing else.
/// Pure rules: which codes are looked up, which registry rows answer, and the call limits. The answer for an unknown code, a code of a customer that is not
/// active (suspended, being made, leaving, deleted) and a malformed code is one and the same, so the lookup never tells whether a customer exists unless it is
/// active and reachable.
/// </summary>
public static class TenantEndpointRules
{
    /// <summary>The one refusal title of the lookup (unknown, inactive or malformed codes alike).</summary>
    public const string NotFound = "errors.tenant_endpoint.not_found";

    /// <summary>The refusal title when a call limit is reached (the same key as the phone rate limits, docs/runbooks/mobile-api.md section 1).</summary>
    public const string RateLimited = "errors.api.rate_limited";

    /// <summary>
    /// The code as the registry keeps it (lower case, 2 to 30 letters or digits, starting with a letter, as <c>TenantCodes</c> provisions them), or null when the
    /// text cannot be any customer's code. Only the shape is checked here, which is public; it says nothing about which codes exist.
    /// </summary>
    public static string? Normalize(string? code)
    {
        if (code is null)
        {
            return null;
        }

        var c = code.Trim().ToLowerInvariant();
        if (c.Length is < 2 or > 30 || c[0] is < 'a' or > 'z')
        {
            return null;
        }

        foreach (var ch in c)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
            {
                return null;
            }
        }

        return c;
    }

    /// <summary>
    /// The host the lookup gives for one registry row, or null. Only an active customer whose production database is in service (ready, migrating or in
    /// maintenance: the phone then meets the customer's own maintenance answer) and that has a primary host name of its production database answers.
    /// </summary>
    public static string? Answer(string? tenantStatus, string? databaseStatus, string? primaryHost)
    {
        if (tenantStatus != "active" || databaseStatus is not ("ready" or "migrating" or "maintenance") || string.IsNullOrWhiteSpace(primaryHost))
        {
            return null;
        }

        return primaryHost;
    }

    /// <summary>
    /// The caller's key for the per-address limit: an IPv4 address as it is, an IPv6 address by its /64 network (one connection usually holds a whole /64, so
    /// counting single addresses would let one caller rotate through them). Null when the server cannot see an address (then only the global limit applies).
    /// </summary>
    public static string? AddressKey(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}

/// <summary>A decision of the lookup's call limits: allowed, or refused with the seconds to wait and which limit (<c>address</c> or <c>global</c>).</summary>
public sealed record TenantEndpointRateDecision(bool Allowed, int RetryAfterSeconds, string? Limit)
{
    public static readonly TenantEndpointRateDecision Yes = new(true, 0, null);
}

/// <summary>
/// Fixed one-minute windows of the lookup, per caller address and for the whole host (one instance per API host; counted in memory and not shared between hosts,
/// like the phone limits, R-715, R-850). The table of addresses holds at most the global limit's entries per minute: a call refused by the global limit adds none.
/// </summary>
public sealed class TenantEndpointRateCounters
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _byAddress = new(StringComparer.Ordinal);
    private long _minute = long.MinValue;
    private int _total;

    public TenantEndpointRateDecision TryAcquire(string? addressKey, int perAddress, int global, DateTimeOffset now)
    {
        var minute = RateWindows.Minute(now);
        lock (_gate)
        {
            if (minute != _minute)
            {
                _minute = minute;
                _byAddress.Clear();
                _total = 0;
            }

            var retry = RateWindows.RetryAfterSeconds(now);
            if (_total >= global)
            {
                return new TenantEndpointRateDecision(false, retry, "global");
            }

            if (addressKey is not null && _byAddress.GetValueOrDefault(addressKey) >= perAddress)
            {
                return new TenantEndpointRateDecision(false, retry, "address");
            }

            _total++;
            if (addressKey is not null)
            {
                _byAddress[addressKey] = _byAddress.GetValueOrDefault(addressKey) + 1;
            }

            return TenantEndpointRateDecision.Yes;
        }
    }
}
