using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>What a clock reset did: the marks now stand at <c>ResetAt</c>; audit entries up to <c>IgnoredUpTo</c> no longer count as a time seen.</summary>
public sealed record ClockResetOutcome(Guid RequestId, DateTimeOffset ResetAt, DateTimeOffset IgnoredUpTo);

/// <summary>
/// Recovery from a forward clock jump (S1.74a2 review M5, ruling R-1256 as amended). A clock set ahead by mistake moves the licence clock marks of
/// <see cref="ClockRollback"/> forward; when the clock is put right, the licence is worked out at the wrong, later time and may lock the customer. The tamper
/// check stays as it is; this is the recorded way back: <see cref="AskAsync"/> (<c>licence clock-reset-request</c>) records the request
/// <c>licence_clock_reset</c>, only while the highest time seen is more than the tolerance ahead of the clock; another platform admin approves it in the console
/// requests (nobody decides their own); <see cref="ApplyAsync"/> (<c>licence clock-reset</c>) applies it within <see cref="ApplyWithin"/> of the approval:
/// both marks are set to the clock, the critical security event <c>kernel.licence.clock_reset</c> names the times now ignored, who asked and who approved, the
/// platform audit records it and the request is marked applied. Audit entries written while the clock was ahead are never changed (append-only); the clock check
/// leaves out of its third store any audit time at or before the latest reset's <c>ignored_up_to</c>.
/// </summary>
public sealed class ClockReset(ControlPlaneOptions options, ISecretStore secrets, IClock clock)
{
    public const string Event = Erp.Kernel.Contracts.Entitlements.LicenceEvents.ClockReset;

    /// <summary>An approval is applied within 24 hours, or asked for again.</summary>
    public static readonly TimeSpan ApplyWithin = TimeSpan.FromHours(24);

    /// <summary>Asks for a reset of <paramref name="code"/>'s licence clock marks; refused unless they are ahead of the clock.</summary>
    public async Task<Guid> AskAsync(PlatformActor actor, string code, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            throw new ArgumentException("A reason (at most 500 characters) is required.", nameof(reason));
        }

        var now = clock.UtcNow;
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        var tenant = await TenantDirectory.FindByCodeAsync(cp, code, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Customer {code} is not registered.");
        var highest = await HighestSeenAsync(cp, tenant, now, ct).ConfigureAwait(false);
        if (!ClockRollback.IsRolledBack(now, highest))
        {
            throw new InvalidOperationException($"The licence clock marks of {code} are not ahead of this server's clock ({highest:O}); there is nothing to reset.");
        }

        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        await PlatformRequestStore.LockCustomerAsync(cp, tx, tenant.TenantId, ct).ConfigureAwait(false); // the question and the new request are one step (G31)
        if (await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.platform_requests where tenant_id = $1 and kind = $2 and (status = 'approved' and decided_at > $3 or (status = 'pending' and expires_at > $4)))",
                ct, tenant.TenantId, PlatformRequestKinds.LicenceClockReset, now - ApplyWithin, now).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"A licence clock reset of {code} is already asked for or approved.");
        }

        var highestText = highest.ToString("O", CultureInfo.InvariantCulture);
        var id = await PlatformRequestStore.InsertAsync(cp, tx, now, actor.Id, PlatformRequestKinds.LicenceClockReset, tenant.TenantId, null, reason.Trim(),
            new { tenant = code, highest_seen = highestText, clock = now.ToString("O", CultureInfo.InvariantCulture) }, ct).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "licence.clock_reset_request", tenant.TenantId, new { code, highest_seen = highestText, request = id }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Applies the approved request of <paramref name="code"/> (approved by another platform admin within the last 24 hours).</summary>
    public async Task<ClockResetOutcome> ApplyAsync(PlatformActor actor, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(ct).ConfigureAwait(false);
        var tenant = await TenantDirectory.FindByCodeAsync(cp, code, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Customer {code} is not registered.");
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        Guid requestId, requester, approver;
        string? asked;
        await using (var command = Sql.Command(cp, tx, """
            select id, requested_by, decided_by, payload ->> 'highest_seen' from cp.platform_requests
            where tenant_id = $1 and kind = $2 and status = 'approved' and decided_at > $3 order by decided_at desc limit 1 for update
            """, [tenant.TenantId, PlatformRequestKinds.LicenceClockReset, now - ApplyWithin]))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"No approved licence clock reset of {code} (an approval is applied within 24 hours); ask with licence clock-reset-request and have another platform admin approve it.");
            }

            (requestId, requester, approver, asked) = (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3));
        }

        // The rule of every held request, again at the point of use: the approver is not the asker.
        if (requester == approver)
        {
            throw new InvalidOperationException("The reset was approved by the person who asked for it; it is not applied.");
        }

        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, ct).ConfigureAwait(false);
        var auditNewest = await AuditNewestAsync(customer, null, ct).ConfigureAwait(false);
        var askedAt = DateTimeOffset.TryParse(asked, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
        var ignoredUpTo = ClockRollback.Highest(now, askedAt, auditNewest);
        await using (var ctx = await customer.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await CustomerLicence.LockCopyAsync(customer, ctx, ct).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(customer, ctx, "update meta.local_entitlement set highest_time_seen = $1, updated_at = $1, updated_by = $2, row_version = row_version + 1",
                ct, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
            await CustomerLicence.RecordAsync(customer, ctx, Event, Erp.Kernel.Infrastructure.Audit.Severities.Critical, new JsonObject
            {
                ["reset_at"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["ignored_up_to"] = ignoredUpTo.ToString("O", CultureInfo.InvariantCulture),
                ["request"] = requestId.ToString(),
                ["requested_by"] = requester.ToString(),
                ["approved_by"] = approver.ToString(),
                ["applied_by"] = actor.Id.ToString(),
            }, BaselineSeed.SystemUserId, now, ct).ConfigureAwait(false);
            await ctx.CommitAsync(ct).ConfigureAwait(false);
        }

        await Sql.ExecuteAsync(cp, tx, "update cp.tenants set licence_time_seen = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
            ct, tenant.TenantId, now, actor.Id).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, """
            update cp.platform_requests set status = 'applied', applied_by = $2, applied_at = $3, updated_at = $3, updated_by = $2, row_version = row_version + 1 where id = $1
            """, ct, requestId, actor.Id, now).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "licence.clock_reset", tenant.TenantId,
            new { code, request = requestId, reset_at = now, ignored_up_to = ignoredUpTo }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new ClockResetOutcome(requestId, now, ignoredUpTo);
    }

    /// <summary>The newest audit time of the customer (change log and security events; ids follow the time they were written).</summary>
    internal static async Task<DateTimeOffset?> AuditNewestAsync(NpgsqlConnection customer, NpgsqlTransaction? tx, CancellationToken ct) =>
        Utc(await IdentityDb.ScalarAsync<DateTime?>(customer, tx, """
            select greatest((select occurred_at from aud.change_log order by id desc limit 1), (select occurred_at from aud.security_events order by id desc limit 1))
            """, ct).ConfigureAwait(false));

    /// <summary>The <c>ignored_up_to</c> of the latest reset, or null when the licence clock was never reset.</summary>
    internal static async Task<DateTimeOffset?> IgnoredUpToAsync(NpgsqlConnection customer, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var text = await IdentityDb.ScalarAsync<string?>(customer, tx,
            "select details ->> 'ignored_up_to' from aud.security_events where event_type = $1 order by id desc limit 1", ct, Event).ConfigureAwait(false);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
    }

    private async Task<DateTimeOffset> HighestSeenAsync(NpgsqlConnection cp, ResolvedTenant tenant, DateTimeOffset now, CancellationToken ct)
    {
        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, ct).ConfigureAwait(false);
        var stores = await ClockRollback.StoresAsync(cp, customer, tenant, ct).ConfigureAwait(false);
        return ClockRollback.Highest(now, stores.ControlPlane, stores.Copy, stores.Audit);
    }

    private static DateTimeOffset? Utc(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(ct).ConfigureAwait(false);
        return cp;
    }
}
