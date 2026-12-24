using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.Host.Api;

/// <summary>
/// The consented online activation and usage report of an on-premises installation (S1.74a2, FR-KRN-ENT-11, R-1378): <see cref="LicenceOnline"/> every hour in
/// this host's background; each step runs at most once a day and only while the customer consented. A failure is the step's state word, never a stopped host.
/// </summary>
public sealed class LicenceOnlineService(LicenceOnline online, ILogger<LicenceOnlineService> log) : BackgroundService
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

    private static readonly Action<ILogger, string, string, Exception?> StepFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, string>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1514742330, nameof(StepFailed)), "Licence online steps for {Code} failed: {Error}");

    private static void StepFailed(ILogger logger, string code, string error) => StepFailedMessage(logger, code, error, null);

    private static readonly Action<ILogger, Exception?> RunFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(590279067, nameof(RunFailed)), "Licence online steps failed");

    private static void RunFailed(ILogger logger, Exception exception) => RunFailedMessage(logger, exception);
}
