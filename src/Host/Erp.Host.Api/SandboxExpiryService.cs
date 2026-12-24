using Erp.Kernel.Infrastructure.ControlPlane.Environments;

namespace Erp.Host.Api;

/// <summary>
/// The sandbox expiry run <c>cp.sandbox_expiry</c> (slice S1.63b, Build item 6): every few minutes the API host retires every sandbox past its date
/// (<see cref="EnvironmentService.ExpireAsync"/>; its retirement is attributed to the platform person who made it). Machine time paces the loop; the date
/// itself is compared with the injected clock. Failures are logged by kind only and tried again at the next round.
/// </summary>
public sealed class SandboxExpiryService(IServiceScopeFactory scopes, TimeSpan interval, ILogger<SandboxExpiryService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var retired = await scope.ServiceProvider.GetRequiredService<EnvironmentService>().ExpireAsync(stoppingToken).ConfigureAwait(false);
                if (retired.Count > 0)
                {
                    Retired(log, retired.Count);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed(log, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private static readonly Action<ILogger, int, Exception?> RetiredMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<int>(LogLevel.Information, new Microsoft.Extensions.Logging.EventId(6331, nameof(Retired)), "cp.sandbox_expiry retired {Count} sandbox(es).");

    private static void Retired(ILogger logger, int count) => RetiredMessage(logger, count, null);

    private static readonly Action<ILogger, string, Exception?> FailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(LogLevel.Error, new Microsoft.Extensions.Logging.EventId(6332, nameof(Failed)), "cp.sandbox_expiry failed with {ErrorType}; it runs again at the next round.");

    private static void Failed(ILogger logger, string errorType) => FailedMessage(logger, errorType, null);
}
