using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.Host.Api;

/// <summary>
/// The consented online activation and usage report of an on-premises installation (S1.74a2, FR-KRN-ENT-11, R-1378): <see cref="LicenceOnline"/> every hour in
/// this host's background; each step runs at most once a day and only while the customer consented. A failure is the step's state word, never a stopped host.
/// </summary>
public sealed partial class LicenceOnlineService(LicenceOnline online, ILogger<LicenceOnlineService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                foreach (var outcome in await online.RunAsync(null, force: false, stoppingToken).ConfigureAwait(false))
                {
                    if (outcome.Error is not null)
                    {
                        StepFailed(log, outcome.Code, outcome.Error);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                RunFailed(log, e);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Licence online steps for {Code} failed: {Error}")]
    private static partial void StepFailed(ILogger logger, string code, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Licence online steps failed")]
    private static partial void RunFailed(ILogger logger, Exception exception);
}
