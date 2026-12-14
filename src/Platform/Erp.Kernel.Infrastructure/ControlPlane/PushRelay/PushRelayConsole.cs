using System.Security.Cryptography;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

/// <summary>
/// The console's push relay page (slice S1.77a Build item 3; R-770 ruling 3, R-778): the licences that registered, their keys, usage and refusals; a block takes
/// effect at once and is done by one person; an unblock is a held request (<see cref="PlatformRequestKinds.PushRelayUnblock"/>) a second platform admin approves
/// (<see cref="ApplyUnblockAsync"/> runs when approved); a key can be revoked; limits can be raised for one licence (R-771). Every change writes the platform audit.
/// A key registers with the licence alone only through a registration window opened here (review S1.77 H1, R-779). It runs on the console's own login (<c>cp_api</c>), never the relay's. The settings shown are this host's (the relay may run in a deployment of its own).
/// </summary>
public sealed class PushRelayConsole(ControlPlaneOptions apiOptions, PushRelayOptions relay, PushRelayUpstream upstream, IClock clock) : IPlatformPushRelay
{
    /// <summary>The largest limit a licence can be given (a typing error of a few zeros is refused).</summary>
    public const int MaxLimit = 10_000_000;

    private const string LicenceSelect = """
        select l.id, l.licence_code, l.status, l.licence_version, l.mobile_apps, l.licence_ends_on, l.licence_checked_at, l.rate_per_minute, l.rate_per_day,
               l.blocked_at, bu.email, l.block_reason,
               (select count(*)::int from cp.push_relay_installations i where i.push_relay_licence_id = l.id and i.revoked_at is null and (i.retires_at is null or i.retires_at > $1)),
               coalesce((select u.sent from cp.push_relay_usage u where u.push_relay_licence_id = l.id and u.window_kind = 'day' and u.window_start = $2), 0),
               coalesce((select u.refused from cp.push_relay_usage u where u.push_relay_licence_id = l.id and u.window_kind = 'day' and u.window_start = $2), 0),
               l.last_refusal_code, l.last_refusal_at,
               (select max(i.last_used_at) from cp.push_relay_installations i where i.push_relay_licence_id = l.id)
        from cp.push_relay_licences l left join cp.platform_users bu on bu.id = l.blocked_by
        """;

    public async Task<PushRelayOverview> ListAsync(PlatformCaller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var rows = await PlatformDb.ReadAsync(c, null, LicenceSelect + " order by l.licence_code", Licence, cancellationToken, now, PushRelayWindows.StartOf(PushRelayWindows.Day, now)).ConfigureAwait(false);
        var windows = await WindowsAsync(c, " where w.used_at is null and w.closed_at is null and w.closes_at > $1", now, cancellationToken, now).ConfigureAwait(false);
        return new PushRelayOverview(relay.Enabled, upstream.Provider is not null, relay.RatePerMinute, relay.RatePerDay, relay.NonceWindowSeconds, relay.DeliveryRetentionDays, rows, windows);
    }

    public async Task<PushRelayLicenceDetail?> GetAsync(PlatformCaller caller, Guid licenceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await DetailAsync(c, licenceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PushRelayConsoleResult> BlockAsync(PlatformCaller caller, Guid licenceId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.push_relay.block";
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LockAsync(c, tx, licenceId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Missing;
        }

        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired : row.Value.Status == "blocked" ? PushRelayConsoleErrors.AlreadyBlocked : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { licence = row.Value.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        var now = clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_licences set status = 'blocked', blocked_at = $2, blocked_by = $3, block_reason = $4, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
            """, cancellationToken, licenceId, now, caller.UserId, reason!.Trim()).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { licence = row.Value.Code, reason = reason.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Detail: await DetailAsync(c, licenceId, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PushRelayConsoleResult> AskUnblockAsync(PlatformCaller caller, Guid licenceId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.request.ask." + PlatformRequestKinds.PushRelayUnblock;
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LockAsync(c, tx, licenceId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Missing;
        }

        var now = clock.UtcNow;
        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : row.Value.Status != "blocked" ? PushRelayConsoleErrors.NotBlocked
            : await OpenUnblockAsync(c, tx, licenceId, now, cancellationToken).ConfigureAwait(false) is not null ? PlatformRequestErrors.AlreadyOpen
            : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { licence = row.Value.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        var id = Guid.CreateVersion7(now);
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.platform_requests (id, kind, tenant_id, target_user_id, reason, payload, requested_by, requested_at, expires_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, null, null, $3, $4, $5, $6, $7, 'pending', $6, $5, $6, $5)
            """, cancellationToken, id, PlatformRequestKinds.PushRelayUnblock, reason!.Trim(), PlatformDb.Json.Of(new { licence_id = licenceId, licence = row.Value.Code }), caller.UserId, now,
            now + PlatformRequestRules.Lifetime).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { request = id, licence = row.Value.Code, reason = reason.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Detail: await DetailAsync(c, licenceId, cancellationToken).ConfigureAwait(false), RequestId: id);
    }

    /// <summary>
    /// Carries out an approved unblock (called by <c>PlatformRequests</c> as the approver, who is never the asker): the licence is active again. Returns the
    /// error key of a refusal (the licence is gone or no longer blocked) and what was done.
    /// </summary>
    public async Task<(string? Error, object Result)> ApplyUnblockAsync(Guid approverId, Guid requestId, JsonElement payload, CancellationToken cancellationToken)
    {
        if (!payload.TryGetProperty("licence_id", out var idValue) || !idValue.TryGetGuid(out var licenceId))
        {
            return (PlatformErrors.InvalidRequest, new { });
        }

        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LockAsync(c, tx, licenceId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Value.Status != "blocked")
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return (row is null ? PlatformErrors.NotFound : PushRelayConsoleErrors.NotBlocked, new { });
        }

        var now = clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_licences set status = 'active', blocked_at = null, blocked_by = null, block_reason = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
            """, cancellationToken, licenceId, now, approverId).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, tx, clock, approverId, "platform.push_relay.unblock", null, new { licence = row.Value.Code, request = requestId }, PlatformAudit.Success, null, null,
            cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (null, new { licence = row.Value.Code });
    }

    public async Task<PushRelayConsoleResult> RevokeKeyAsync(PlatformCaller caller, Guid installationId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.push_relay.revoke_key";
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var key = (await PlatformDb.ReadAsync(c, tx, """
            select i.push_relay_licence_id, i.key_id, i.revoked_at, l.licence_code from cp.push_relay_installations i join cp.push_relay_licences l on l.id = i.push_relay_licence_id
            where i.id = $1 for update of i
            """, r => (Licence: r.GetGuid(0), KeyId: r.GetString(1), Revoked: !r.IsDBNull(2), Code: r.GetString(3)), cancellationToken, installationId).ConfigureAwait(false)).FirstOrDefault();
        if (key.KeyId is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Missing;
        }

        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired : key.Revoked ? PushRelayConsoleErrors.KeyAlreadyRevoked : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { licence = key.Code, key = key.KeyId, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        var now = clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_installations set revoked_at = $2, revoked_by = $3, revoke_reason = $4, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
            """, cancellationToken, installationId, now, caller.UserId, reason!.Trim()).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { licence = key.Code, key = key.KeyId, reason = reason.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Detail: await DetailAsync(c, key.Licence, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The longest a registration window stays open (review S1.77 H1).</summary>
    public const int MaxWindowHours = 72;

    private const string WindowSelect = """
        select w.id, w.licence_code, w.opened_at, w.closes_at, ou.email, w.reason, w.used_at, w.used_key_id, w.closed_at, cu.email
        from cp.push_relay_windows w left join cp.platform_users ou on ou.id = w.opened_by left join cp.platform_users cu on cu.id = w.closed_by
        """;

    public async Task<PushRelayConsoleResult> OpenWindowAsync(PlatformCaller caller, string? licenceCode, int? hours, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.push_relay.window_open";
        var code = licenceCode?.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : code is not { Length: > 0 and <= 40 } || hours is not (> 0 and <= MaxWindowHours) ? PushRelayConsoleErrors.WindowInvalid
            : null;
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (error is null)
        {
            // One open window per licence at a time (two people opening one at the same moment wait for each other).
            await PlatformDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('cp.push_relay_windows:' || $1))", cancellationToken, code!).ConfigureAwait(false);
            if (await PlatformDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cp.push_relay_windows where licence_code = $1 and used_at is null and closed_at is null and closes_at > $2)",
                    cancellationToken, code!, now).ConfigureAwait(false))
            {
                error = PlatformRequestErrors.AlreadyOpen;
            }
        }

        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { licence = code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        var id = Guid.CreateVersion7(now);
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.push_relay_windows (id, licence_code, opened_by, opened_at, closes_at, reason, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $4, $3, $4, $3, 1)
            """, cancellationToken, id, code!, caller.UserId, now, now.AddHours(hours!.Value), reason!.Trim()).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { window = id, licence = code, hours, reason = reason.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Window: (await WindowsAsync(c, " where w.id = $1", now, cancellationToken, id).ConfigureAwait(false)).Single());
    }

    public async Task<PushRelayConsoleResult> CloseWindowAsync(PlatformCaller caller, Guid windowId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.push_relay.window_close";
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var window = (await PlatformDb.ReadAsync(c, tx, "select licence_code, used_at is null and closed_at is null and closes_at > $2 from cp.push_relay_windows where id = $1 for update",
            r => (Code: r.GetString(0), Open: r.GetBoolean(1)), cancellationToken, windowId, now).ConfigureAwait(false)).FirstOrDefault();
        if (window.Code is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Missing;
        }

        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired : !window.Open ? PushRelayConsoleErrors.WindowNotOpen : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { window = windowId, licence = window.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        await PlatformDb.ExecuteAsync(c, tx, "update cp.push_relay_windows set closed_at = $2, closed_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
            cancellationToken, windowId, now, caller.UserId).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { window = windowId, licence = window.Code, reason = reason!.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Window: (await WindowsAsync(c, " where w.id = $1", now, cancellationToken, windowId).ConfigureAwait(false)).Single());
    }

    /// <summary>Windows read with <see cref="WindowSelect"/> and <paramref name="where"/> over <paramref name="values"/>; <paramref name="now"/> decides open or expired.</summary>
    private static Task<List<PushRelayWindowRow>> WindowsAsync(NpgsqlConnection c, string where, DateTimeOffset now, CancellationToken ct, params object?[] values) =>
        PlatformDb.ReadAsync(c, null, WindowSelect + where + " order by w.opened_at desc limit 50", r =>
        {
            var closes = r.GetFieldValue<DateTimeOffset>(3);
            var used = At(r, 6);
            var closed = At(r, 8);
            var state = used is not null ? "used" : closed is not null ? "closed" : closes > now ? "open" : "expired";
            return new PushRelayWindowRow(r.GetGuid(0), r.GetString(1), state, r.GetFieldValue<DateTimeOffset>(2), closes, r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), used,
                r.IsDBNull(7) ? null : r.GetString(7), closed, r.IsDBNull(9) ? null : r.GetString(9));
        }, ct, values);

    public async Task<PushRelayConsoleResult> SetLimitsAsync(PlatformCaller caller, Guid licenceId, int? perMinute, int? perDay, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        const string Action = "platform.push_relay.limits";
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LockAsync(c, tx, licenceId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Missing;
        }

        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : perMinute is <= 0 or > MaxLimit || perDay is <= 0 or > MaxLimit || (perMinute is { } m && perDay is { } d && m > d) ? PushRelayConsoleErrors.LimitInvalid
            : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller, Action, new { licence = row.Value.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PushRelayConsoleResult.Refused(error);
        }

        var now = clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_licences set rate_per_minute = $2, rate_per_day = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
            """, cancellationToken, licenceId, perMinute, perDay, now, caller.UserId).ConfigureAwait(false);
        await AuditAsync(c, tx, caller, Action, new { licence = row.Value.Code, before = new { per_minute = row.Value.PerMinute, per_day = row.Value.PerDay },
            after = new { per_minute = perMinute, per_day = perDay }, reason = reason!.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRelayConsoleResult(true, Detail: await DetailAsync(c, licenceId, cancellationToken).ConfigureAwait(false));
    }

    private async Task<PushRelayLicenceDetail?> DetailAsync(NpgsqlConnection c, Guid licenceId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var licence = (await PlatformDb.ReadAsync(c, null, LicenceSelect + " where l.id = $3", Licence, ct, now, PushRelayWindows.StartOf(PushRelayWindows.Day, now), licenceId).ConfigureAwait(false))
            .FirstOrDefault();
        if (licence is null)
        {
            return null;
        }

        var keys = await PlatformDb.ReadAsync(c, null, """
            select i.id, i.key_id, i.public_key, i.registered_at, i.replaces_key_id, i.retires_at, i.revoked_at, ru.email, i.revoke_reason, i.last_used_at
            from cp.push_relay_installations i left join cp.platform_users ru on ru.id = i.revoked_by
            where i.push_relay_licence_id = $1 order by i.registered_at desc, i.key_id
            """, r =>
            {
                var retires = At(r, 5);
                var revoked = At(r, 6);
                var state = revoked is not null ? "revoked" : retires is { } end ? (end > now ? "retiring" : "retired") : "active";
                return new PushRelayInstallationRow(r.GetGuid(0), r.GetString(1), state, Convert.ToHexStringLower(SHA256.HashData(r.GetFieldValue<byte[]>(2)))[..16],
                    r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetString(4), retires, revoked, r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), At(r, 9));
            }, ct, licenceId).ConfigureAwait(false);
        var today = PushRelayWindows.StartOf(PushRelayWindows.Day, now);
        var days = await PlatformDb.ReadAsync(c, null, """
            select window_start, sent, refused from cp.push_relay_usage
            where push_relay_licence_id = $1 and window_kind = 'day' and window_start > $2 order by window_start desc
            """, r => new PushRelayDayRow(DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(0).UtcDateTime), r.GetInt32(1), r.GetInt32(2)), ct, licenceId, today.AddDays(-14)).ConfigureAwait(false);
        var outcomes = await PlatformDb.ReadAsync(c, null, """
            select outcome_code, count(*)::int from cp.push_relay_deliveries where push_relay_licence_id = $1 and sent_at > $2 group by outcome_code order by outcome_code
            """, r => new PushRelayOutcomeRow(r.GetString(0), r.GetInt32(1)), ct, licenceId, now.AddDays(-7)).ConfigureAwait(false);
        return new PushRelayLicenceDetail(licence, keys, days, outcomes, await OpenUnblockAsync(c, null, licenceId, now, ct).ConfigureAwait(false),
            await WindowsAsync(c, " where w.licence_code = $1", now, ct, licence.LicenceCode).ConfigureAwait(false));
    }

    /// <summary>The open (waiting, or approved and not applied) unblock request of a licence, if any.</summary>
    private static Task<Guid?> OpenUnblockAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid licenceId, DateTimeOffset now, CancellationToken ct) =>
        PlatformDb.ScalarAsync<Guid?>(c, tx, """
            select id from cp.platform_requests
            where kind = 'push_relay_unblock' and payload ->> 'licence_id' = $1::text and ((status = 'pending' and expires_at > $2) or status = 'approved')
            order by requested_at desc limit 1
            """, ct, licenceId, now);

    private static async Task<(string Code, string Status, int? PerMinute, int? PerDay)?> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid licenceId, CancellationToken ct) =>
        (await PlatformDb.ReadAsync(c, tx, "select licence_code, status, rate_per_minute, rate_per_day from cp.push_relay_licences where id = $1 for update",
            r => ((string Code, string Status, int? PerMinute, int? PerDay)?)(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3)),
            ct, licenceId).ConfigureAwait(false)).FirstOrDefault();

    private PushRelayLicenceRow Licence(NpgsqlDataReader r)
    {
        int? perMinute = r.IsDBNull(7) ? null : r.GetInt32(7);
        int? perDay = r.IsDBNull(8) ? null : r.GetInt32(8);
        var limits = PushRelayRules.Limits(perMinute, perDay, relay.RatePerMinute, relay.RatePerDay);
        return new PushRelayLicenceRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5),
            r.GetFieldValue<DateTimeOffset>(6), perMinute, perDay, limits?.PerMinute, limits?.PerDay, At(r, 9), r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11),
            r.GetInt32(12), r.GetInt32(13), r.GetInt32(14), r.IsDBNull(15) ? null : r.GetString(15), At(r, 16), At(r, 17));
    }

    private Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction? tx, PlatformCaller caller, string action, object details, string outcome, PlatformRequestInfo request, CancellationToken ct) =>
        PlatformAudit.WriteAsync(c, tx, clock, caller.UserId, action, null, details, outcome, request.IpAddress, request.CorrelationId, ct);

    private static DateTimeOffset? At(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}

/// <summary>
/// The relay's purge (slice S1.77a Build item 4; R-780): nonces older than twice the longest time window the relay accepts (a request that old is refused by its time anyway), minute
/// counts older than two days, and delivery records and day counts older than <c>PushRelay:DeliveryRetentionDays</c>. Nothing is purged when the setting is
/// not given (no default retention). Runs on the relay's own login.
/// </summary>
public static class PushRelayPurge
{
    public sealed record Result(int Nonces, int Minutes, int Deliveries, int Days);

    public static async Task<Result> RunAsync(PushRelayOptions options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ConnectionString is null)
        {
            return new Result(0, 0, 0, 0);
        }

        await using var c = new NpgsqlConnection(options.ConnectionString);
        await c.OpenAsync(cancellationToken).ConfigureAwait(false);
        // Review S1.77 L8: the longest window the relay can ever be set to, so raising the setting never reopens a replay whose nonce was purged.
        var nonces = await PlatformDb.ExecuteAsync(c, null, "delete from cp.push_relay_nonces where seen_at < $1", cancellationToken,
            now.AddSeconds(-2 * PushRelayRules.MaxWindowSeconds)).ConfigureAwait(false);
        var minutes = await PlatformDb.ExecuteAsync(c, null, "delete from cp.push_relay_usage where window_kind = 'minute' and window_start < $1", cancellationToken, now.AddDays(-2)).ConfigureAwait(false);
        int deliveries = 0, days = 0;
        if (options.DeliveryRetentionDays is { } keep)
        {
            var before = now.AddDays(-keep);
            deliveries = await PlatformDb.ExecuteAsync(c, null, "delete from cp.push_relay_deliveries where sent_at < $1", cancellationToken, before).ConfigureAwait(false);
            days = await PlatformDb.ExecuteAsync(c, null, "delete from cp.push_relay_usage where window_kind = 'day' and window_start < $1", cancellationToken, before).ConfigureAwait(false);
        }

        return new Result(nonces, minutes, deliveries, days);
    }
}
