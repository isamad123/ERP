using Erp.BuildingBlocks.Application.Tenancy;

namespace Erp.Kernel.Application.ControlPlane.Tenancy;

/// <summary>
/// FR-KRN-TEN-09 and the approved S1.03 plan: the access mode is the most restrictive of what the tenant status, the
/// database status and the licence state allow. Data is never deleted or hidden by this; only serving stops. Slice S1.09b:
/// the licence state is worked out from the entitlement's dates (<see cref="Erp.Kernel.Domain.Entitlements.LicenceStates"/>);
/// a suspended customer is served exactly as a locked licence (ruling Q5): sign-in, the licence page and the allowed exports.
/// </summary>
public static class TenantAccessPolicy
{
    public static TenantAccessMode Decide(string tenantStatus, string databaseStatus, string? licenceState)
    {
        var byTenant = tenantStatus switch
        {
            "active" => TenantAccessMode.Full,
            // G19 (R-3372): a customer who leaves still signs in, sees the licence page and takes the copy of all data along; everything else is closed.
            "suspended" or "offboarding" => TenantAccessMode.Locked,
            "provisioning" => TenantAccessMode.Unavailable,
            _ => TenantAccessMode.NotFound, // deleted, or a status this code does not know: fail closed
        };

        // Migrations are expand-and-contract, so a database being migrated keeps serving; a failed one is in maintenance.
        var byDatabase = databaseStatus switch
        {
            "ready" or "migrating" => TenantAccessMode.Full,
            "creating" or "maintenance" => TenantAccessMode.Unavailable,
            _ => TenantAccessMode.NotFound,
        };

        var byEntitlement = licenceState switch
        {
            "active" or "warning" or "grace" => TenantAccessMode.Full,
            "read_only" => TenantAccessMode.ReadOnly,
            _ => TenantAccessMode.Locked, // locked, or no current entitlement: fail closed
        };

        return (TenantAccessMode)Math.Min(Math.Min((int)byTenant, (int)byDatabase), (int)byEntitlement);
    }
}
