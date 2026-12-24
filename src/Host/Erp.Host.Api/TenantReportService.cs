using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

namespace Erp.Host.Api;

/// <summary>The tenant report on a timer (S1.74b, R-1512, R-1513): sizes, job queues and installed packs of each production customer database, recorded in the control plane.</summary>
public sealed class TenantReportService(TenantReports reports, TimeSpan interval, ILogger<TenantReportService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                foreach (var outcome in await reports.RefreshAsync(null, stoppingToken).ConfigureAwait(false))
                {
                    if (!outcome.Ok)
                    {
                        CustomerFailed(log, outcome.Customer, outcome.Error ?? "unknown");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed(log, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private static readonly Action<ILogger, string, string, Exception?> CustomerFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, string>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(6341, nameof(CustomerFailed)), "cp.tenant_report could not measure {Customer}: {ErrorType}.");

    private static void CustomerFailed(ILogger logger, string customer, string errorType) => CustomerFailedMessage(logger, customer, errorType, null);

    private static readonly Action<ILogger, string, Exception?> FailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(LogLevel.Error, new Microsoft.Extensions.Logging.EventId(6342, nameof(Failed)), "cp.tenant_report failed with {ErrorType}; it runs again at the next round.");

    private static void Failed(ILogger logger, string errorType) => FailedMessage(logger, errorType, null);
}
