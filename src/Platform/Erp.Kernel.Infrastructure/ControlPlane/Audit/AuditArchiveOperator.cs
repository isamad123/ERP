using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Documents;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Audit;

/// <summary>
/// The operator's removal of archived audit months from a customer's live log (command <c>audit archive-drop</c>; FR-KRN-AUD-05, review S1.74a1 H1). The worker's archive
/// job only archives and verifies; removing a month is the database owner's alone (<c>aud.drop_archived_partition</c> is not granted to the application login), so this
/// runs on the owner's login, verifies each archive file again from the file store and only then asks the database to drop the month, which writes a critical security
/// event naming the platform operator. Nothing here runs in an API or worker host.
/// </summary>
public static class AuditArchiveOperator
{
    public static async Task<AuditArchiveRun> DropAsync(ControlPlaneOptions controlPlane, ISecretStore secrets, IClock clock, IFileStore store, PlatformActor actor, string tenantCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(controlPlane);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantCode);
        var host = await TenantHosts.PrimaryAsync(controlPlane, tenantCode, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {tenantCode} is not registered.");
        var tenant = await new TenantDirectory(controlPlane).FindByHostAsync(host, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {tenantCode} has no database yet.");
        await using var owner = NpgsqlDataSource.Create(await TenantProvisioner.ConnectionStringAsync(secrets, tenant, TenantLogins.Owner, cancellationToken).ConfigureAwait(false));
        var context = new TenantContext();
        context.Bind(tenant, TenantAccessMode.Full, owner);
        var archives = new AuditArchives(context, context, clock, store, new FileEncryption(context, secrets), controlPlane);
        return await archives.DropAsync(BaselineSeed.SystemUserId, "platform:" + actor.Email, cancellationToken).ConfigureAwait(false);
    }
}
