using Erp.Kernel.Domain.Entitlements;

namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>
/// The one health word of a customer in the platform list (FR-ADM-PLT-01; slice S1.17b, R-359). From what the control plane knows, never from the
/// customer's data: <c>critical</c> when the licence is locked or the database is retired or in maintenance for a customer that should be running;
/// <c>attention</c> when the customer is suspended, being created or migrated, the licence is warning, in grace or read-only (or none is
/// installed), or no backup was taken in the last <see cref="BackupMaxAge"/>; otherwise <c>healthy</c>.
/// </summary>
public static class CustomerHealth
{
    public const string Healthy = "healthy";
    public const string Attention = "attention";
    public const string Critical = "critical";

    public static readonly IReadOnlyList<string> All = [Healthy, Attention, Critical];

    /// <summary>A backup older than this (or none) needs attention; the product's daily backups leave room for a missed night.</summary>
    public static readonly TimeSpan BackupMaxAge = TimeSpan.FromDays(3);

    public static string Decide(string tenantStatus, string databaseStatus, string? licenceState, DateTimeOffset? lastBackupAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tenantStatus);
        ArgumentNullException.ThrowIfNull(databaseStatus);
        if (licenceState == LicenceStates.Locked || (tenantStatus == "active" && databaseStatus is "retired" or "maintenance"))
        {
            return Critical;
        }

        if (tenantStatus != "active" || databaseStatus != "ready" || licenceState is null or LicenceStates.Warning or LicenceStates.Grace or LicenceStates.ReadOnly
            || lastBackupAt is not { } backup || now - backup > BackupMaxAge)
        {
            return Attention;
        }

        return Healthy;
    }
}
