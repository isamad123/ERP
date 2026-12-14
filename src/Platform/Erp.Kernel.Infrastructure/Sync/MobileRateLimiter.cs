using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Sync;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// The counters of the phone rate limits, one per API host (singleton): fixed one-minute windows per customer, phone and person. Counted in memory on each host and
/// not shared between hosts (R-715): a burst spread over several hosts may pass up to one host's share more, like the API-client windows (R-208).
/// </summary>
public sealed class MobileRateCounters
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);

    private sealed class Window
    {
        public long Minute { get; set; }

        public Dictionary<Guid, int> Devices { get; } = [];

        public Dictionary<Guid, int> Users { get; } = [];

        public int Total { get; set; }
    }

    public MobileRateDecision TryAcquire(string tenant, Guid userId, Guid deviceId, int deviceLimit, int userLimit, int tenantLimit, DateTimeOffset now)
    {
        var minute = RateWindows.Minute(now);
        lock (_gate)
        {
            if (!_windows.TryGetValue(tenant, out var w) || w.Minute != minute)
            {
                w = new Window { Minute = minute };
                _windows[tenant] = w;
            }

            var retry = RateWindows.RetryAfterSeconds(now);
            if (w.Devices.GetValueOrDefault(deviceId) >= deviceLimit)
            {
                return new MobileRateDecision(false, retry, "device");
            }

            if (w.Users.GetValueOrDefault(userId) >= userLimit)
            {
                return new MobileRateDecision(false, retry, "user");
            }

            if (w.Total >= tenantLimit)
            {
                return new MobileRateDecision(false, retry, "tenant");
            }

            w.Devices[deviceId] = w.Devices.GetValueOrDefault(deviceId) + 1;
            w.Users[userId] = w.Users.GetValueOrDefault(userId) + 1;
            w.Total++;
            return MobileRateDecision.Yes;
        }
    }
}

/// <summary>The phone rate limits of a request (slice S1.61b Build item 6): the customer's settings, read from the host's settings cache.</summary>
public sealed class MobileRateLimiter(MobileRateCounters counters, ITenantContext tenant, ISettings settings, IClock clock) : IMobileRateLimiter
{
    public async Task<MobileRateDecision> TryAcquireAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await IntAsync(KernelSettingKeys.ItgMobileRatePerMinuteDevice, 300, cancellationToken).ConfigureAwait(false);
        var user = await IntAsync(KernelSettingKeys.ItgMobileRatePerMinuteUser, 600, cancellationToken).ConfigureAwait(false);
        var all = await IntAsync(KernelSettingKeys.ItgMobileTenantRatePerMinute, 30000, cancellationToken).ConfigureAwait(false);
        return counters.TryAcquire(tenant.TenantCode, userId, deviceId, device, user, all, clock.UtcNow);
    }

    private async Task<int> IntAsync(string key, int fallback, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : fallback;
    }
}
