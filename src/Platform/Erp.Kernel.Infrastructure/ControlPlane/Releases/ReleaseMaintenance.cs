using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;

namespace Erp.Kernel.Infrastructure.ControlPlane.Releases;

/// <summary>One customer's maintenance against the release being installed.</summary>
/// <remarks>Review S1.74a2 M1: <paramref name="Unverified"/> = the stored licence does not verify, so its maintenance date is not taken and the release is blocked.</remarks>
public sealed record MaintenanceCheck(string Code, DateOnly? MaintenanceExpiresAt, string ReleaseVersion, DateOnly ReleasedOn, bool Blocked, bool Unverified = false);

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

    /// <summary>
    /// The check of one customer, from the entitlement in force (or the newest stored one when none is in force yet). Review S1.74a2 M1 (R-1386): the date is taken
    /// only from a row whose signature verifies; a row that does not is blocked (<see cref="MaintenanceCheck.Unverified"/>).
    /// </summary>
    public static async Task<MaintenanceCheck> CheckAsync(ControlPlaneOptions options, ResolvedTenant tenant, DateOnly today, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var record = EntitlementSelection.InForce(tenant.Entitlements, today) ?? tenant.Entitlements.OrderByDescending(e => e.Version).FirstOrDefault();
        return await OfAsync(options, tenant.CustomerCode, record, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MaintenanceCheck> OfAsync(ControlPlaneOptions options, string code, EntitlementRecord? record, CancellationToken cancellationToken)
    {
        var (version, releasedOn) = Shipped;
        if (record is not null && await Entitlements.StoredLicenceCheck.RecordProblemAsync(options, code, record, cancellationToken).ConfigureAwait(false) is not null)
        {
            return new MaintenanceCheck(code, null, version, releasedOn, Blocked: true, Unverified: true);
        }

        var end = record is null ? null : LicenceSnapshots.TryParse(record)?.Term.MaintenanceExpiresAt;
        return new MaintenanceCheck(code, end, version, releasedOn, IsBlocked(end, releasedOn));
    }

    /// <summary>
    /// Every registered customer against the shipped release, read with SQL the previous release's control plane already has (the check runs before
    /// <c>migrate</c>, R-1258); an empty control plane (a first installation) has no customer to check. Each row's signature is verified (M1).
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

        // The licence id column arrives with this release's control-plane script; before it, no file carries one.
        var hasLicenceId = await Platform.Sql.ScalarAsync<bool>(cp, null,
            "select exists (select 1 from information_schema.columns where table_schema = 'cp' and table_name = 'entitlements' and column_name = 'licence_id')",
            cancellationToken).ConfigureAwait(false);
        var rows = new List<(string Code, EntitlementRecord? Record)>();
        await using (var command = Platform.Sql.Command(cp, null, $"""
            select t.code, e.id, e.version, e.status, e.edition, e.effective_from, e.expires_at, e.claims::text, e.signature, e.signing_key_id, {(hasLicenceId ? "e.licence_id" : "null::uuid")}
            from cp.tenants t
            left join lateral (select * from cp.entitlements x
                               where x.tenant_id = t.id and x.status <> 'superseded' and (x.status <> 'scheduled' or x.effective_from <= $1)
                               order by x.version desc limit 1) e on true
            where t.status in ('active', 'suspended', 'offboarding') order by t.code
            """, [today]))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : new EntitlementRecord(reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                    reader.GetFieldValue<DateOnly>(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6), reader.GetString(7))
                {
                    Signature = Convert.ToBase64String(reader.GetFieldValue<byte[]>(8)),
                    SigningKeyId = reader.GetString(9),
                    LicenceId = reader.IsDBNull(10) ? null : reader.GetGuid(10),
                }));
            }
        }

        var checks = new List<MaintenanceCheck>();
        foreach (var (code, record) in rows)
        {
            checks.Add(await OfAsync(options, code, record, cancellationToken).ConfigureAwait(false));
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
