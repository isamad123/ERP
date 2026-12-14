using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Notifications;

namespace Erp.Kernel.Infrastructure.Notifications;

/// <summary>
/// The outbound guard of the bound customer database (slice S1.63b, Build item 8): production reaches everyone; a copy reaches only the addresses of its
/// control-plane allow-list (<c>cp.tenant_databases.outbound_allowlist</c>, compared without case). A copy that is bound in a way that does not say what its
/// allow-list is reaches nobody (fails closed).
/// </summary>
public sealed class OutboundGuard(ITenantContext tenant) : IOutboundGuard
{
    public bool IsCopy => tenant.EnvironmentType != EnvironmentTypes.Production;

    public bool MayReach(string channel, string recipient)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!IsCopy)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(recipient) || tenant is not TenantContext { IsResolved: true } bound)
        {
            return false;
        }

        var wanted = recipient.Trim();
        return bound.Tenant.OutboundAllowlist.Any(a => string.Equals(a.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
    }
}
