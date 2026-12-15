using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

namespace Erp.Host.Api;

/// <summary>
/// The push relay's purge run (slice S1.77a Build item 4; R-780): on the relay's deployment only, every <c>PushRelay:PurgeMinutes</c> the nonces past the window,
/// old minute counts and (when <c>PushRelay:DeliveryRetentionDays</c> is set) old delivery records and day counts are deleted on the relay's own login
/// (<see cref="PushRelayPurge"/>). Machine time paces the loop; ages are compared with the injected clock. Failures are logged by kind only.
/// </summary>
public sealed partial class PushRelayPurgeService(PushRelayOptions options, IClock clock, ILogger<PushRelayPurgeService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.PurgeMinutes));
        do
        {
            try
            {
                var purged = await PushRelayPurge.RunAsync(options, clock.UtcNow, stoppingToken).ConfigureAwait(false);
                if (purged.Nonces + purged.Minutes + purged.Deliveries + purged.Days > 0)
                {
                    Purged(log, purged.Nonces, purged.Deliveries);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed(log, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 6341, Level = LogLevel.Information, Message = "cp.push_relay_purge removed {Nonces} nonce(s) and {Deliveries} delivery record(s).")]
    private static partial void Purged(ILogger logger, int nonces, int deliveries);

    [LoggerMessage(EventId = 6342, Level = LogLevel.Error, Message = "cp.push_relay_purge failed with {ErrorType}; it runs again at the next round.")]
    private static partial void Failed(ILogger logger, string errorType);
}
