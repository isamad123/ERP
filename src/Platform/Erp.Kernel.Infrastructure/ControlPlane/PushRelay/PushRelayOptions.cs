using Erp.Kernel.Contracts.Sync;
using Microsoft.Extensions.Configuration;

namespace Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

/// <summary>
/// Settings of the push relay (slice S1.77a Build items 4 and 5; R-770 ruling 3, R-780). Host settings, since the relay serves no customer: <c>PushRelay:Enabled</c>,
/// the relay's own control-plane login <c>ConnectionStrings:ControlPlaneRelay</c> (role <c>cp_relay</c>, R-771), <c>PushRelay:RatePerMinute</c>,
/// <c>PushRelay:RatePerDay</c>, <c>PushRelay:NonceWindowSeconds</c> (the slice's <c>push.relay.rate_per_minute</c>, <c>.rate_per_day</c>,
/// <c>.nonce_window_seconds</c>) and <c>PushRelay:DeliveryRetentionDays</c>. None has a default: an unset limit or window makes the relay refuse and say so;
/// an unset retention keeps delivery records (nothing is purged that nobody chose to purge). <c>PushRelay:PurgeMinutes</c> is how often the purge runs (10; at most once a day, 1440).
/// </summary>
public sealed record PushRelayOptions(
    bool Enabled,
    string? ConnectionString,
    int? RatePerMinute,
    int? RatePerDay,
    int? NonceWindowSeconds,
    int? DeliveryRetentionDays,
    int PurgeMinutes)
{
    public static PushRelayOptions From(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new PushRelayOptions(
            bool.TryParse(config["PushRelay:Enabled"], out var enabled) && enabled,
            config.GetConnectionString("ControlPlaneRelay") is { Length: > 0 } relay ? relay : null,
            Positive(config["PushRelay:RatePerMinute"]),
            Positive(config["PushRelay:RatePerDay"]),
            Positive(config["PushRelay:NonceWindowSeconds"]) is { } window && window <= Erp.Kernel.Application.ControlPlane.PushRelay.PushRelayRules.MaxWindowSeconds ? window : null,
            Positive(config["PushRelay:DeliveryRetentionDays"]),
            Math.Min(Positive(config["PushRelay:PurgeMinutes"]) ?? 10, 1440));
    }

    /// <summary>A positive whole number, or null (unset, empty, zero, negative or not a number all mean "not set").</summary>
    public static int? Positive(string? text) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}

/// <summary>The provider the relay sends through (the FCM adapter of the relay's own deployment, R-771); null when the relay has none configured.</summary>
public sealed record PushRelayUpstream(IPushProvider? Provider);
