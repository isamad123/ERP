using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;

namespace Erp.Kernel.Infrastructure.ControlPlane.Releases;

/// <summary>One customer's maintenance against the release being installed.</summary>
public sealed record MaintenanceCheck(string Code, DateOnly? MaintenanceExpiresAt, string ReleaseVersion, DateOnly ReleasedOn, bool Blocked);

/// <summary>
/// The maintenance block of perpetual licences (S1.74a-r1, FR-KRN-ENT-09, ruling R-1258): a release dated after a customer's <c>term.maintenance_expires_at</c> is
/// not installed for that customer. <c>release maintenance-check</c> (called by <c>install.sh</c> before anything is replaced) answers for every customer, and
/// <c>migrate</c> and fleet runs refuse a blocked customer with <c>licence_maintenance_expired</c> as a second line, changing nothing; the installed version keeps
/// working whatever the date. A licence without a maintenance date is never blocked. The release's date is the newest line of the embedded release catalogue.
/// </summary>
public static class ReleaseMaintenance
{
    public const string Refusal = "licence_maintenance_expired";

    /// <summary>The release this build ships: the newest catalogue line.</summary>
    public static (string Version, DateOnly ReleasedOn) Shipped { get; } = Load();

    /// <summary>True when the maintenance ended before the release's date.</summary>
    public static bool IsBlocked(DateOnly? maintenanceExpiresAt, DateOnly releasedOn) => maintenanceExpiresAt is { } end && end < releasedOn;

    /// <summary>The check of one customer, from the entitlement in force (or the newest stored one when none is in force yet).</summary>
    public static MaintenanceCheck Check(ResolvedTenant tenant, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var record = EntitlementSelection.InForce(tenant.Entitlements, today) ?? tenant.Entitlements.OrderByDescending(e => e.Version).FirstOrDefault();
        var end = record is null ? null : LicenceSnapshots.TryParse(record)?.Term.MaintenanceExpiresAt;
        var (version, releasedOn) = Shipped;
        return new MaintenanceCheck(tenant.CustomerCode, end, version, releasedOn, IsBlocked(end, releasedOn));
    }

    /// <summary>
    /// Every registered customer against the shipped release, read with SQL the previous release's control plane already has (the check runs before
    /// <c>migrate</c>, R-1258); an empty control plane (a first installation) has no customer to check.
    /// </summary>
    public static async Task<IReadOnlyList<MaintenanceCheck>> CheckAllAsync(ControlPlaneOptions options, DateOnly today, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var cp = new Npgsql.NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await Platform.Sql.ScalarAsync<bool>(cp, null, "select to_regclass('cp.entitlements') is not null", cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        await using var command = Platform.Sql.Command(cp, null, """
            select t.code, (select e.claims -> 'term' ->> 'maintenance_expires_at' from cp.entitlements e
                            where e.tenant_id = t.id and e.status <> 'superseded' and (e.status <> 'scheduled' or e.effective_from <= $1)
                            order by e.version desc limit 1)
            from cp.tenants t where t.status in ('active', 'suspended') order by t.code
            """, [today]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var (version, releasedOn) = Shipped;
        var checks = new List<MaintenanceCheck>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateOnly? end = reader.IsDBNull(1) ? null : DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            checks.Add(new MaintenanceCheck(reader.GetString(0), end, version, releasedOn, IsBlocked(end, releasedOn)));
        }

        return checks;
    }

    private static (string, DateOnly) Load()
    {
        using var stream = typeof(ReleaseMaintenance).Assembly.GetManifestResourceStream("Erp.Kernel.Infrastructure.ControlPlane.Releases.release-catalogue.json")
            ?? throw new InvalidOperationException("The release catalogue is not embedded.");
        var newest = JsonNode.Parse(stream)!["releases"]!.AsArray()
            .Select(r => (Version: r!["version"]!.GetValue<string>(), On: DateOnly.ParseExact(r["releasedOn"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture)))
            .OrderBy(r => r.On).Last();
        return (newest.Version, newest.On);
    }
}
