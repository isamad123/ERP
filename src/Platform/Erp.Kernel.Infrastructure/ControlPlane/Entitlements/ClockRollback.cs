using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// Clock rollback (S1.74a-r1, FR-KRN-ENT-07, ruling R-1256): the highest clock time seen for a customer is kept in three independent stores, the customer's
/// licence copy (<c>meta.local_entitlement.highest_time_seen</c>), the control plane (<c>cp.tenants.licence_time_seen</c>) and the newest audit entry
/// (change log and security events, whose UUIDv7 ids follow the time they were written). A clock more than <see cref="Tolerance"/> behind the highest records the
/// critical security event <c>kernel.licence.clock_rollback</c> at most once a day (the security alerts of S1.74a1 send it on); the licence is then worked out at the
/// highest time, so turning the clock back never revives an expired licence. Nothing else is blocked. A clock that was set ahead by mistake is recovered by a
/// second person's approved reset (<see cref="ClockReset"/>, review M5, R-1256 as amended), never by turning this check off.
/// </summary>
public static class ClockRollback
{
    public const string Event = Erp.Kernel.Contracts.Entitlements.LicenceEvents.ClockRollback;

    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>Reads the three stores, records a rollback once a day, moves both high-water marks to <paramref name="now"/> when it is later; returns the highest time seen.</summary>
    public static async Task<DateTimeOffset> CheckAsync(NpgsqlConnection cp, NpgsqlConnection customer, ResolvedTenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var (controlPlane, copy, audit) = await StoresAsync(cp, customer, tenant, cancellationToken).ConfigureAwait(false);
        var highest = Highest(now, controlPlane, copy, audit);
        if (IsRolledBack(now, highest))
        {
            await using var tx = await customer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await CustomerLicence.LockCopyAsync(customer, tx, cancellationToken).ConfigureAwait(false);
            var recent = await IdentityDb.ScalarAsync<bool>(customer, tx,
                "select exists (select 1 from aud.security_events where event_type = $1 and occurred_at > $2)", cancellationToken, Event, now.AddDays(-1)).ConfigureAwait(false);
            if (!recent)
            {
                var eventId = await CustomerLicence.RecordAsync(customer, tx, Event, Erp.Kernel.Infrastructure.Audit.Severities.Critical, new JsonObject
                {
                    ["clock"] = now.ToString("O", CultureInfo.InvariantCulture),
                    ["highest_seen"] = highest.ToString("O", CultureInfo.InvariantCulture),
                    ["behind_minutes"] = (long)(highest - now).TotalMinutes,
                    ["stores"] = new JsonObject
                    {
                        ["control_plane"] = controlPlane?.ToString("O", CultureInfo.InvariantCulture),
                        ["licence_copy"] = copy?.ToString("O", CultureInfo.InvariantCulture),
                        ["audit"] = audit?.ToString("O", CultureInfo.InvariantCulture),
                    },
                }, BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);

                // The alert goes out now: the operations check reads critical events after its last check, which a clock turned back has not reached yet.
                await Jobs.OpsAlerts.RaiseAsync(customer, tx, AlertKinds.AuditCritical, $"{AlertKinds.AuditCritical}:{eventId}", Jobs.OpsAlerts.Critical,
                    new { security_event_id = eventId, event_type = Event, severity = Jobs.OpsAlerts.Critical, occurred_at = now }, null, now, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Only ever forward: a rolled-back clock never lowers a mark.
        await Sql.ExecuteAsync(cp, null, "update cp.tenants set licence_time_seen = greatest(coalesce(licence_time_seen, $2), $2) where id = $1", cancellationToken, tenant.TenantId, highest).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(customer, null, "update meta.local_entitlement set highest_time_seen = greatest(highest_time_seen, $1) where highest_time_seen < $1", cancellationToken, highest).ConfigureAwait(false);
        return highest;
    }

    /// <summary>
    /// The three stores. The audit store leaves out a newest entry at or before the latest reset's <c>ignored_up_to</c> (review M5, R-1256 as amended: entries written
    /// while the clock was ahead stay, append-only, but no longer count once a second person approved the reset); entries written after it count again.
    /// </summary>
    public static async Task<(DateTimeOffset? ControlPlane, DateTimeOffset? Copy, DateTimeOffset? Audit)> StoresAsync(NpgsqlConnection cp, NpgsqlConnection customer, ResolvedTenant tenant,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var controlPlane = Utc(await Sql.ScalarAsync<DateTime?>(cp, null, "select licence_time_seen from cp.tenants where id = $1", cancellationToken, tenant.TenantId).ConfigureAwait(false));
        var copy = Utc(await IdentityDb.ScalarAsync<DateTime?>(customer, null, "select max(highest_time_seen) from meta.local_entitlement", cancellationToken).ConfigureAwait(false));
        var audit = await ClockReset.AuditNewestAsync(customer, null, cancellationToken).ConfigureAwait(false);
        if (audit is { } newest && await ClockReset.IgnoredUpToAsync(customer, null, cancellationToken).ConfigureAwait(false) is { } ignored && newest <= ignored)
        {
            audit = null;
        }

        return (controlPlane, copy, audit);
    }

    private static DateTimeOffset? Utc(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    /// <summary>The highest of the clock and the stores.</summary>
    public static DateTimeOffset Highest(DateTimeOffset now, params DateTimeOffset?[] stores)
    {
        ArgumentNullException.ThrowIfNull(stores);
        var highest = now;
        foreach (var value in stores)
        {
            if (value is { } v && v > highest)
            {
                highest = v;
            }
        }

        return highest;
    }

    /// <summary>True when the clock is more than five minutes behind the highest time seen.</summary>
    public static bool IsRolledBack(DateTimeOffset now, DateTimeOffset highest) => highest - now > Tolerance;
}
