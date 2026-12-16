using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Domain.Settings;
using Erp.Kernel.Infrastructure.Settings;

namespace Erp.Kernel.Infrastructure.Entitlements;

/// <summary>
/// Works out a licence from stored entitlements, the customer's time zone and the clock (slice S1.09 rulings Q4, Q6 and
/// B1). The API host, the licence loop and the operator commands all use this one rule.
/// </summary>
public static class LicenceSnapshots
{
    /// <remarks>
    /// S1.74a-r1: <paramref name="highestSeen"/> is the highest clock time recorded for the customer (FR-KRN-ENT-07, R-1256): the licence is worked out at the
    /// later of it and <paramref name="now"/>, so turning the clock back never revives an expired licence. A licence in force whose id is on a verified
    /// revocation list gives read-only use at most (FR-KRN-ENT-10, R-1259): never locked by the revocation itself, never more than read-only.
    /// </remarks>
    public static LicenceSnapshot Compute(IEnumerable<EntitlementRecord> records, string timeZone, DateTimeOffset now, Func<EntitlementRecord, EntitlementClaims?> claimsOf, DateTimeOffset? highestSeen = null)
    {
        ArgumentNullException.ThrowIfNull(claimsOf);
        if (highestSeen is { } seen && seen > now)
        {
            now = seen;
        }

        var zone = LicenceStates.Zone(timeZone);
        var today = LicenceStates.Today(now, zone);
        var inForce = EntitlementSelection.InForce(records, today);
        var claims = inForce is null ? null : claimsOf(inForce);
        if (inForce is null || claims is null)
        {
            return LicenceSnapshot.None(today, zone.Id);
        }

        var (state, next, nextState) = LicenceStates.At(inForce.ExpiresAt, claims.Term, today);
        if (inForce.Revoked && state is LicenceStates.Active or LicenceStates.Warning or LicenceStates.Grace)
        {
            (state, next, nextState) = (LicenceStates.ReadOnly, null, null);
        }

        return new LicenceSnapshot(inForce, claims, state, today, zone.Id, next, nextState);
    }

    /// <summary>Parses stored claims; claims that no longer pass the key catalogue give no licence (fail closed: Locked).</summary>
    public static EntitlementClaims? TryParse(EntitlementRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            return EntitlementCatalogs.Parse(record.ClaimsJson);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}

/// <summary>
/// The API host's licence resolver (design note D1): the customer-layer <c>org.time_zone</c> comes from the host's settings
/// cache (no extra read while nothing changes), the claims of each stored entitlement are parsed once per host.
/// </summary>
/// <remarks>
/// Review S1.74a2 M1 (R-1386): the licence of every request is worked out only from a stored row whose signature still verifies (<see cref="ControlPlane.Entitlements.StoredLicenceCheck"/>,
/// cached per row); a row changed after signing gives no licence (locked), as at the worker. Without control-plane options (unit hosts) the check is not made.
/// </remarks>
public sealed class LicenceResolver(SettingsCache cache, IClock clock, ControlPlane.ControlPlaneOptions? controlPlane = null,
    ControlPlane.Entitlements.EntitlementTrust? trust = null) : ILicenceResolver
{
    private readonly ConcurrentDictionary<string, EntitlementClaims?> _claims = new(StringComparer.Ordinal); // by claims text: stored claims never change once signed

    public async ValueTask<LicenceSnapshot> ResolveAsync(ResolvedTenant tenant, DbDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var snapshot = await cache.GetAsync(tenant.Code, dataSource, cancellationToken).ConfigureAwait(false);
        var timeZone = "Asia/Karachi";
        if (snapshot.Definitions.TryGetValue(KernelSettingKeys.OrgTimeZone, out var row))
        {
            var customerValues = snapshot.Values[KernelSettingKeys.OrgTimeZone]
                .Where(v => v.Value.Layer is SettingLayers.Pack or SettingLayers.Tenant).Select(v => v.Value);
            var resolved = SettingResolution.Resolve(row.Definition, customerValues);
            if (resolved.Value.ValueKind == JsonValueKind.String)
            {
                timeZone = resolved.Value.GetString()!;
            }
        }

        var licence = LicenceSnapshots.Compute(tenant.Entitlements, timeZone, clock.UtcNow, r => _claims.GetOrAdd(r.ClaimsJson, _ => LicenceSnapshots.TryParse(r)), tenant.LicenceTimeSeen);
        if (controlPlane is not null && licence.Entitlement is not null
            && await ControlPlane.Entitlements.StoredLicenceCheck.ProblemAsync(controlPlane.WithTrust(trust), tenant, clock.UtcNow, cancellationToken).ConfigureAwait(false) is not null)
        {
            return LicenceSnapshot.None(licence.Today, licence.TimeZone);
        }

        return licence;
    }
}
