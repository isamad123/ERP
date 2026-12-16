using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>The bound customer's field classes from the settings snapshot (FR-ADM-SEC-05; slice S1.74a): null when there are none.</summary>
public sealed class FieldClassOverlaySource(SettingsCache cache, ITenantContext context, ITenantConnectionProvider tenant) : IFieldClassOverlaySource
{
    public async Task<FieldClassOverlay?> CurrentAsync(CancellationToken cancellationToken)
    {
        var snapshot = await cache.GetAsync(context.TenantCode, tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return snapshot.FieldClasses.IsEmpty ? null : snapshot.FieldClasses;
    }
}
