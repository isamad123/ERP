namespace Erp.Kernel.Infrastructure.ControlPlane;

/// <summary>Server settings of the control plane and of customer-database connections (S1.03).</summary>
public sealed class ControlPlaneOptions
{
    /// <summary>Connection string of the control-plane database (from server settings, never the repository).</summary>
    public required string ConnectionString { get; init; }

    /// <summary>Statement timeout set on every customer-database connection (FR-KRN-TEN-03). Default 30 seconds.</summary>
    public int StatementTimeoutSeconds { get; init; } = 30;

    /// <summary>How long a host-name lookup is cached, so a suspension takes effect within this time. Default 30 seconds.</summary>
    public int HostCacheSeconds { get; init; } = 30;

    /// <summary>Connection pool size per customer database and process. Default 20.</summary>
    public int MaxPoolSizePerTenant { get; init; } = 20;

    /// <summary>
    /// Host setting <c>Deployment:Mode</c> (S1.74a-r1, FR-KRN-TEN-07, R-1253): <c>saas</c> (the default, today's behaviour) or <c>on_prem</c> (one customer,
    /// licences verified only against the vendor keys built into the release, <see cref="Entitlements.EntitlementTrust"/>).
    /// </summary>
    public string DeploymentMode { get; init; } = DeploymentModes.Saas;

    /// <summary>The trusted vendor keys of an on-premises installation; null = the list built into this release. Tests give their own.</summary>
    public Entitlements.EntitlementTrust? Trust { get; init; }

    /// <summary>These options with another trust list (tests give the API host theirs as a service, S1.74a-r1); the same options when <paramref name="trust"/> is null.</summary>
    public ControlPlaneOptions WithTrust(Entitlements.EntitlementTrust? trust) => trust is null ? this : new()
    {
        ConnectionString = ConnectionString, StatementTimeoutSeconds = StatementTimeoutSeconds, HostCacheSeconds = HostCacheSeconds,
        MaxPoolSizePerTenant = MaxPoolSizePerTenant, DeploymentMode = DeploymentMode, Trust = trust,
    };

    /// <summary>The keys a licence must verify with: the built-in list on premises (R-1255), null in SaaS (the control plane's registered keys).</summary>
    /// <remarks>Review S1.74a2 H1: a release built with vendor keys (an on-premises build) uses them whatever the options say; such a build never starts as SaaS.</remarks>
    public Entitlements.EntitlementTrust? LicenceTrust =>
        DeploymentMode == DeploymentModes.OnPrem ? Trust ?? Entitlements.EntitlementTrust.Embedded
        : Entitlements.EntitlementTrust.Embedded.Count > 0 ? Entitlements.EntitlementTrust.Embedded : null;
}

/// <summary>The two deployment modes of the host setting <c>Deployment:Mode</c> (S1.74a-r1, R-1253); they equal the licence claim <c>deployment</c>.</summary>
public static class DeploymentModes
{
    public const string Saas = "saas";
    public const string OnPrem = "on_prem";

    /// <summary>
    /// The mode of a setting value: absent is <c>saas</c>; anything but the two words is refused (a typing mistake must not fall back to SaaS rules). Review S1.74a2 H1
    /// (R-1385): the mode belongs to the build, not only to the configuration: a release that carries the vendor's licence keys (<c>package.sh --entitlement-trust</c>,
    /// an on-premises build) starts only as <c>on_prem</c>; set to <c>saas</c> or left unset, every host and the migrator refuse to start.
    /// </summary>
    public static string FromSetting(string? value) => FromSetting(value, Entitlements.EntitlementTrust.Embedded);

    /// <summary>As <see cref="FromSetting(string?)"/> with the keys built into the release named (tests).</summary>
    public static string FromSetting(string? value, Entitlements.EntitlementTrust builtIn)
    {
        ArgumentNullException.ThrowIfNull(builtIn);
        var mode = value switch
        {
            null or "" => Saas,
            Saas or OnPrem => value,
            _ => throw new InvalidOperationException($"Deployment:Mode must be {Saas} or {OnPrem}, not '{value}'."),
        };
        return builtIn.Count > 0 && mode != OnPrem
            ? throw new InvalidOperationException("This release is built for an on-premises installation (it carries the vendor's licence keys): Deployment:Mode must be on_prem.")
            : mode;
    }
}

/// <summary>The database logins of one customer (CR-004): each is a member of the spec 03 section 3.7 role of the same purpose.</summary>
public static class TenantLogins
{
    public const string Owner = "owner";
    public const string ReadWrite = "rw";
    public const string ReadOnly = "ro";
    public const string Audit = "audit";
    public const string Backup = "backup";

    /// <summary>Spec 03 section 3.7 roles without login. app_owner is not a shared role: each customer's owner login owns its own database.</summary>
    public static readonly IReadOnlyList<string> GroupRoles = ["app_rw", "app_ro", "app_audit", "backup"];

    public static readonly IReadOnlyList<(string Kind, string? GroupRole)> All =
    [
        (Owner, null), (ReadWrite, "app_rw"), (ReadOnly, "app_ro"), (Audit, "app_audit"), (Backup, "backup"),
    ];

    /// <summary>Secret reference of one login: <c>{app_secret_ref}/{kind}</c>.</summary>
    public static string SecretRef(string appSecretRef, string kind) => appSecretRef + "/" + kind;

    public static string DatabaseName(string tenantCode) => "erp_t_" + tenantCode;

    public static string LoginName(string tenantCode, string kind) => "erp_t_" + tenantCode + "_" + kind;

    /// <summary>
    /// A UAT or sandbox copy's own database (slice S1.63b, R-754): <c>erp_e_{code}_{environment}</c>, never the <c>erp_t_</c> form of a customer's production
    /// database, so provisioning and the fleet never take a copy for a customer.
    /// </summary>
    public static string EnvironmentDatabaseName(string tenantCode, string envType) => "erp_e_" + tenantCode + "_" + envType;

    /// <summary>A copy's own logins (R-754): production's logins cannot connect to the copy and the copy's cannot connect to production.</summary>
    public static string EnvironmentLoginName(string tenantCode, string envType, string kind) => "erp_e_" + tenantCode + "_" + envType + "_" + kind;
}
