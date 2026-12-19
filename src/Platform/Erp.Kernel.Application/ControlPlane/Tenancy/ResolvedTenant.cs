namespace Erp.Kernel.Application.ControlPlane.Tenancy;

/// <summary>
/// A customer as the control plane knows it: registry row, its production database, its stored entitlements (current and
/// scheduled; the state is worked out from their dates, slice S1.09b) and the modules installed in its database.
/// </summary>
public sealed record ResolvedTenant(
    Guid TenantId,
    string Code,
    string Status,
    Guid TenantDatabaseId,
    string DatabaseName,
    string DatabaseStatus,
    string ClusterHost,
    int ClusterPort,
    string AppSecretRef,
    IReadOnlyList<EntitlementRecord> Entitlements,
    IReadOnlySet<string> InstalledModules)
{
    /// <summary>
    /// <c>production</c>, <c>uat</c> or <c>sandbox</c> (slice S1.63b, FR-KRN-TEN-05). A UAT or sandbox copy is a separate database whose <see cref="Code"/>
    /// is the runtime code <c>code-uat</c> or <c>code-sandbox</c>; <see cref="CustomerCode"/> is the customer's own code.
    /// </summary>
    public string EnvType { get; init; } = EnvironmentTypes.Production;

    /// <summary>The customer's code (cp.tenants.code); equal to <see cref="Code"/> for the production database.</summary>
    public string CustomerCode { get => _customerCode ?? Code; init => _customerCode = value; }

    private readonly string? _customerCode;

    /// <summary>A copy's test recipients: the only e-mail addresses it may send to (slice S1.63b, item 8). Empty sends nothing.</summary>
    public IReadOnlyList<string> OutboundAllowlist { get; init; } = [];

    /// <summary>When the production backup a copy was made from was taken (shown on its banner).</summary>
    public DateTimeOffset? SourceTakenAt { get; init; }

    /// <summary>When a sandbox is retired.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The highest clock time recorded for the customer (cp.tenants.licence_time_seen, S1.74a-r1, R-1256): the licence is never worked out earlier.</summary>
    public DateTimeOffset? LicenceTimeSeen { get; init; }

    public bool IsProduction => EnvType == EnvironmentTypes.Production;
}

/// <summary>The environments of a customer (slice S1.63b, FR-KRN-TEN-05; D-47: each is its own database).</summary>
public static class EnvironmentTypes
{
    public const string Production = "production";
    public const string Uat = "uat";
    public const string Sandbox = "sandbox";

    public static readonly IReadOnlyList<string> Copies = [Uat, Sandbox];
}

/// <summary>
/// Runtime codes of customer databases (slice S1.63b, R-751): the customer's code for production, <c>code-uat</c> and <c>code-sandbox</c> for its copies.
/// </summary>
public static class EnvironmentCodes
{
    public static string Of(string customerCode, string envType) =>
        envType == EnvironmentTypes.Production ? customerCode : customerCode + "-" + envType;

    /// <summary>The customer's code and the copy's environment (null for a production code). An unknown suffix is not a copy: it is looked up as a customer code and found by nobody.</summary>
    public static (string Customer, string? Environment) Split(string runtimeCode)
    {
        ArgumentNullException.ThrowIfNull(runtimeCode);
        var dash = runtimeCode.LastIndexOf('-');
        if (dash > 0 && EnvironmentTypes.Copies.Contains(runtimeCode[(dash + 1)..], StringComparer.Ordinal))
        {
            return (runtimeCode[..dash], runtimeCode[(dash + 1)..]);
        }

        return (runtimeCode, null);
    }
}

/// <summary>Looks customers up in the control plane (cp.tenant_domains, FR-KRN-TEN-04).</summary>
public interface ITenantDirectory
{
    /// <summary>The customer that owns <paramref name="normalizedHost"/>, or null when no customer does.</summary>
    ValueTask<ResolvedTenant?> FindByHostAsync(string normalizedHost, CancellationToken cancellationToken);
}

/// <summary>The pooled data source of a customer's own database, as the application login (app_rw).</summary>
public interface ITenantDataSourceFactory
{
    ValueTask<System.Data.Common.DbDataSource> GetAsync(ResolvedTenant tenant, CancellationToken cancellationToken);
}
