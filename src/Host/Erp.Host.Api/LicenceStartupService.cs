using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.Host.Api;

/// <summary>Runs the start-up licence check (S1.74a-r1, FR-KRN-ENT-07) once in the background of this host; it never delays or stops the start.</summary>
public sealed class LicenceStartupService(LicenceStartupCheck check) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => check.RunOnceAtStartAsync(stoppingToken);
}
