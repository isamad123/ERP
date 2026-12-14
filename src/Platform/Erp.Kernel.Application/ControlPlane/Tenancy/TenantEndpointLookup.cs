namespace Erp.Kernel.Application.ControlPlane.Tenancy;

/// <summary>
/// The public tenant-endpoint lookup of the phone's setup (slice S1.65b Build item 6, R-622, R-850): company code → the customer's primary host name, nothing else.
/// Answers null for an unknown code, a customer that is not active or whose production database is not in service, and a malformed code alike
/// (<see cref="Erp.Kernel.Domain.ControlPlane.TenantEndpointRules"/>).
/// </summary>
public interface ITenantEndpointLookup
{
    Task<string?> HostOfAsync(string? code, CancellationToken cancellationToken);
}
