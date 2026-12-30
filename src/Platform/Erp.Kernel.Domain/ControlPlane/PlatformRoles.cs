using Erp.Kernel.Domain.Identity;

namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>
/// Platform roles and what each may do (FR-ADM-PLT-10; slice S1.17 Build item 3, ruling Q3). One role per person; the
/// roles separate provisioning, licensing and support. The matrix is fixed product rules, not settings (ruling Q4).
/// </summary>
public static class PlatformRoles
{
    public const string PlatformAdmin = "platform_admin";
    public const string Provisioning = "provisioning";
    public const string Licensing = "licensing";
    public const string Support = "support";
    public const string ReadOnly = "read_only";

    public static readonly IReadOnlyList<string> All = [PlatformAdmin, Provisioning, Licensing, Support, ReadOnly];

    private static readonly Dictionary<string, string[]> Grants = new(StringComparer.Ordinal)
    {
        [PlatformAdmin] = [PlatformPermissions.UsersManage, PlatformPermissions.AuditRead, PlatformPermissions.TenantsRead, PlatformPermissions.Approve, PlatformPermissions.TenantAdminRecovery, PlatformPermissions.TenantsLegalHold,
            PlatformPermissions.FleetRead, PlatformPermissions.EnvironmentsRead, PlatformPermissions.SupportRead, PlatformPermissions.PushRelayRead, PlatformPermissions.PushRelayManage,
            PlatformPermissions.TenantsDelete],
        [Provisioning] = [PlatformPermissions.TenantsRead, PlatformPermissions.TenantsProvision, PlatformPermissions.TenantsLifecycle, PlatformPermissions.TenantsMail, PlatformPermissions.PacksPublish,
            PlatformPermissions.FleetRead, PlatformPermissions.FleetRun, PlatformPermissions.FleetRetry, PlatformPermissions.EnvironmentsRead, PlatformPermissions.EnvironmentsManage],
        [Licensing] = [PlatformPermissions.TenantsRead, PlatformPermissions.EntitlementsManage, PlatformPermissions.Approve, PlatformPermissions.PushRelayRead, PlatformPermissions.PushRelayManage],
        [Support] = [PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead, PlatformPermissions.Backups, PlatformPermissions.FleetRead, PlatformPermissions.EnvironmentsRead,
            PlatformPermissions.SupportRead, PlatformPermissions.SupportRequest, PlatformPermissions.PushRelayRead],
        [ReadOnly] = [PlatformPermissions.TenantsRead, PlatformPermissions.AuditRead],
    };

    public static bool IsRole(string? role) => role is not null && Grants.ContainsKey(role);

    /// <summary>True when <paramref name="role"/> holds <paramref name="permission"/>; an unknown role holds nothing.</summary>
    public static bool Allows(string? role, string permission) =>
        role is not null && Grants.TryGetValue(role, out var permissions) && permissions.Contains(permission, StringComparer.Ordinal);

    /// <summary>The permissions of a role, for the console's menus (empty for an unknown role).</summary>
    public static IReadOnlyList<string> PermissionsOf(string? role) =>
        role is not null && Grants.TryGetValue(role, out var permissions) ? permissions : [];
}

/// <summary>Platform permissions (S1.17). Codes are stable: they appear in the platform audit when an action is refused.</summary>
public static class PlatformPermissions
{
    public const string UsersManage = "platform.users.manage";
    public const string AuditRead = "platform.audit.read";
    public const string TenantsRead = "platform.tenants.read";
    public const string TenantsProvision = "platform.tenants.provision";
    public const string TenantsLifecycle = "platform.tenants.lifecycle";

    /// <summary>Starting an approved deletion of a customer who left (G19, R-3372; platform admins only, never the person who asked: provisioning asks).</summary>
    public const string TenantsDelete = "platform.tenants.delete";
    public const string TenantsMail = "platform.tenants.mail";
    public const string TenantAdminRecovery = "platform.tenants.admin_recovery";

    /// <summary>Legal hold on or off for a customer (S1.17b, ruling Q8: platform admins only).</summary>
    public const string TenantsLegalHold = "platform.tenants.legal_hold";
    public const string EntitlementsManage = "platform.entitlements.manage";
    public const string Backups = "platform.backups";
    public const string PacksPublish = "platform.packs.publish";

    /// <summary>The fleet dashboard: runs, tenants in maintenance, module versions (S1.63a, R-677).</summary>
    public const string FleetRead = "platform.fleet.read";

    /// <summary>Planning, starting, pausing, resuming and aborting fleet runs; asking for maintenance or a rollback (S1.63a, R-677).</summary>
    public const string FleetRun = "platform.fleet.run";

    /// <summary>Retrying or holding a tenant a fleet run left in maintenance (S1.63a, R-677).</summary>
    public const string FleetRetry = "platform.fleet.retry";

    /// <summary>The UAT and sandbox copies of customers: list and masking reports (S1.63b, R-756).</summary>
    public const string EnvironmentsRead = "platform.environments.read";

    /// <summary>Making and retiring UAT and sandbox copies (S1.63b, R-756).</summary>
    public const string EnvironmentsManage = "platform.environments.manage";

    /// <summary>Support grants: one's own and every grant's state and use (S1.63b, R-760).</summary>
    public const string SupportRead = "platform.support.read";

    /// <summary>Asking a customer for a support grant, opening and withdrawing one's own (S1.63b, R-760; support staff only).</summary>
    public const string SupportRequest = "platform.support.request";

    /// <summary>The push relay page: licences using the relay, their keys, usage and refusals (S1.77a, R-778).</summary>
    public const string PushRelayRead = "platform.push_relay.read";

    /// <summary>Blocking a relay licence at once, asking for its unblock, revoking an installation key, raising a licence's limits (S1.77a, R-778).</summary>
    public const string PushRelayManage = "platform.push_relay.manage";

    /// <summary>Approving another platform user's request (part S1.17b; never one's own, FR-XM-32 by analogy).</summary>
    public const string Approve = "platform.requests.approve";
}

/// <summary>
/// The fixed sign-in policy of vendor staff (ruling Q4): authenticator always, no e-mail code, no remembered device,
/// lockout after 5 failures for 15 minutes, idle 15 minutes, absolute 8 hours. Password length and kinds are the
/// product's customer defaults (S1.05 ruling Q5); there is no history or expiry for platform passwords.
/// </summary>
public static class PlatformSignInPolicy
{
    public const int IdleMinutes = 15;
    public const int AbsoluteMinutes = 8 * 60;
    public const int ActivationHours = 72;
    public const int ChallengeMinutes = 10;

    public static readonly PasswordPolicy Password = new(MinLength: 10, MinCharacterKinds: 3, HistoryCount: 0, ExpiryDays: 0, LockoutThreshold: 5, LockoutMinutes: 15);

    /// <summary>A session is over when revoked, past its absolute end, or idle for <see cref="IdleMinutes"/> or more.</summary>
    public static string? EndReason(DateTimeOffset now, DateTimeOffset lastSeenAt, DateTimeOffset expiresAt, DateTimeOffset? revokedAt) =>
        revokedAt is not null ? "revoked"
        : now >= expiresAt ? "absolute_timeout"
        : now - lastSeenAt >= TimeSpan.FromMinutes(IdleMinutes) ? "idle_timeout"
        : null;
}
