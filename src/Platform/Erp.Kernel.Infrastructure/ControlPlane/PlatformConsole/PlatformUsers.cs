using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;


/// <summary>
/// Platform users and roles (FR-ADM-PLT-10; slice S1.17 Build item 3, ruling Q3), done by a platform admin. One role per
/// person; nobody changes, disables or resets themselves; the last active platform admin who can sign in is never demoted
/// or disabled. A new person or a reset one gets a one-time activation link (72 hours) to set a password and an
/// authenticator. Every action, and every refusal, is in cp.platform_audit.
/// </summary>
public sealed class PlatformUsers(ControlPlaneOptions options, IClock clock) : IPlatformUsers
{
    public async Task<IReadOnlyList<PlatformUserRow>> ListAsync(PlatformCaller caller, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var rows = await RowsAsync(connection, null, null, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, "platform.users.list", null, new { count = rows.Count }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return rows;
    }

    public async Task<PlatformAdminResult> CreateAsync(PlatformCaller caller, string? email, string? displayName, string? role, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var mail = email?.Trim().ToLowerInvariant();
        var name = displayName?.Trim();
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string? error = !PlatformEmails.IsValid(mail) ? PlatformErrors.EmailInvalid
            : string.IsNullOrEmpty(name) || name.Length > 200 ? PlatformErrors.InvalidRequest
            : !PlatformRoles.IsRole(role) ? PlatformErrors.RoleInvalid
            : null;
        if (error is null && await PlatformDb.ScalarAsync<bool>(connection, tx, "select exists (select 1 from cp.platform_users where email = $1 and not is_deleted)", cancellationToken, mail).ConfigureAwait(false))
        {
            error = PlatformErrors.EmailTaken;
        }

        if (error is not null)
        {
            return await RefuseAsync(connection, tx, caller, "platform.users.create", null, error, request, cancellationToken).ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        try
        {
            await PlatformDb.ExecuteAsync(connection, tx, """
                insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, false, 'active', $5, $6, $5, $6)
                """, cancellationToken, id, mail, name, role, now, caller.UserId).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PlatformAdminResult.Refused(PlatformErrors.EmailTaken);
        }

        var activation = await IssueActivationAsync(connection, tx, id, caller.UserId, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, caller.UserId, "platform.users.create", null, new { user = id, email = mail, role }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var row = (await RowsAsync(connection, tx, id, now, cancellationToken).ConfigureAwait(false))[0];
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAdminResult(true, Activation: activation, User: row);
    }

    public Task<PlatformAdminResult> ChangeRoleAsync(PlatformCaller caller, Guid userId, string? role, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        ChangeAsync(caller, userId, reason, "platform.users.role", request, async (connection, tx, target, now) =>
        {
            if (!PlatformRoles.IsRole(role))
            {
                return PlatformErrors.RoleInvalid;
            }

            if (target.Role == role)
            {
                return null;
            }

            if (target.Role == PlatformRoles.PlatformAdmin && await IsLastAdminAsync(connection, tx, target.Id, cancellationToken).ConfigureAwait(false))
            {
                return PlatformErrors.LastAdmin;
            }

            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_users set role = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                cancellationToken, target.Id, role, now, caller.UserId).ConfigureAwait(false);
            return null;
        }, target => new { user = target.Id, from = target.Role, to = role }, cancellationToken);

    /// <summary>Disables (every session ends at once) or enables a person.</summary>
    public Task<PlatformAdminResult> ChangeStatusAsync(PlatformCaller caller, Guid userId, string? status, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        ChangeAsync(caller, userId, reason, "platform.users.status", request, async (connection, tx, target, now) =>
        {
            if (status is not ("active" or "disabled"))
            {
                return PlatformErrors.InvalidRequest;
            }

            if (target.Status == status)
            {
                return null;
            }

            if (status == "disabled" && target.Role == PlatformRoles.PlatformAdmin && await IsLastAdminAsync(connection, tx, target.Id, cancellationToken).ConfigureAwait(false))
            {
                return PlatformErrors.LastAdmin;
            }

            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_users set status = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                cancellationToken, target.Id, status, now, caller.UserId).ConfigureAwait(false);
            if (status == "disabled")
            {
                await PlatformDb.RevokeAllSessionsAsync(connection, tx, target.Id, "user_disabled", now, cancellationToken).ConfigureAwait(false);
                await PlatformDb.ExpireTokensAsync(connection, tx, target.Id, null, caller.UserId, now, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }, target => new { user = target.Id, from = target.Status, to = status }, cancellationToken);

    /// <summary>
    /// Lost authenticator or password: the person's password and authenticators are removed, every session and link ends, and
    /// a new activation link is issued. The last platform admin who can sign in is never reset by another (they could not sign in
    /// until they use the link); a single admin is recovered by the migrator's <c>platform admin-link</c>.
    /// </summary>
    public async Task<PlatformAdminResult> ResetSignInAsync(PlatformCaller caller, Guid userId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        PlatformActivation? activation = null;
        var result = await ChangeAsync(caller, userId, reason, "platform.users.reset_sign_in", request, async (connection, tx, target, now) =>
        {
            if (target.Status != "active")
            {
                return PlatformErrors.InvalidRequest;
            }

            await PlatformDb.ExecuteAsync(connection, tx, "delete from cp.platform_credentials where platform_user_id = $1", cancellationToken, target.Id).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_mfa_devices set status = 'revoked', updated_at = $2, updated_by = $3, row_version = row_version + 1 where platform_user_id = $1 and status <> 'revoked'",
                cancellationToken, target.Id, now, caller.UserId).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_users set mfa_enrolled = false, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
                cancellationToken, target.Id, now, caller.UserId).ConfigureAwait(false);
            await PlatformDb.RevokeAllSessionsAsync(connection, tx, target.Id, "sign_in_reset", now, cancellationToken).ConfigureAwait(false);
            activation = await IssueActivationAsync(connection, tx, target.Id, caller.UserId, now, cancellationToken).ConfigureAwait(false);
            return null;
        }, target => new { user = target.Id }, cancellationToken).ConfigureAwait(false);
        return result.Done ? result with { Activation = activation } : result;
    }

    /// <summary>A new activation link for a person who has not activated yet (the earlier link stops working).</summary>
    public async Task<PlatformAdminResult> NewActivationLinkAsync(PlatformCaller caller, Guid userId, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        PlatformActivation? activation = null;
        var result = await ChangeAsync(caller, userId, "activation link", "platform.users.activation_link", request, async (connection, tx, target, now) =>
        {
            if (target.Status != "active" || target.MfaEnrolled)
            {
                return PlatformErrors.InvalidRequest;
            }

            activation = await IssueActivationAsync(connection, tx, target.Id, caller.UserId, now, cancellationToken).ConfigureAwait(false);
            return null;
        }, target => new { user = target.Id }, cancellationToken).ConfigureAwait(false);
        return result.Done ? result with { Activation = activation } : result;
    }

    public async Task<PlatformAuditPage> AuditAsync(PlatformCaller caller, PlatformAuditQuery query, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(request);
        var limit = Math.Clamp(query.Limit, 1, 200);
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(connection, null, """
            select a.id, a.occurred_at, a.platform_user_id, u.email, a.action, a.outcome, t.code, host(a.ip_address), a.correlation_id, a.details::text
            from cp.platform_audit a
            left join cp.platform_users u on u.id = a.platform_user_id
            left join cp.tenants t on t.id = a.tenant_id
            where ($1::timestamptz is null or a.occurred_at >= $1)
              and ($2::timestamptz is null or a.occurred_at < $2)
              and ($3::uuid is null or a.platform_user_id = $3)
              and ($4::text is null or a.action like $4 || '%')
              and ($5::text is null or a.outcome = $5)
              and ($6::text is null or t.code = $6)
              and ($7::timestamptz is null or (a.occurred_at, a.id) < ($7, $8::uuid))
            order by a.occurred_at desc, a.id desc
            limit $9
            """, r => new PlatformAuditRow(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetGuid(8), r.GetString(9)),
            cancellationToken, query.From, query.To, query.PlatformUserId, Like(query.Action), query.Outcome, query.TenantCode?.Trim().ToLowerInvariant(),
            query.Before, query.BeforeId ?? Guid.Empty, limit + 1).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, "platform.audit.search", null,
            new { from = query.From, to = query.To, user = query.PlatformUserId, action = query.Action, outcome = query.Outcome, tenant = query.TenantCode },
            PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return new PlatformAuditPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <summary>Records a refused request (missing role) so the audit shows attempts as well as actions.</summary>
    public async Task RecordRefusalAsync(PlatformCaller caller, string action, string permission, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, action, null, new { permission, role = caller.Role }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
    }

    private delegate Task<string?> Change(NpgsqlConnection connection, NpgsqlTransaction tx, PlatformDb.Account target, DateTimeOffset now);

    private async Task<PlatformAdminResult> ChangeAsync(PlatformCaller caller, Guid userId, string? reason, string action, PlatformRequestInfo request,
        Change change, Func<PlatformDb.Account, object> details, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Platform admins are locked first, in one order, so two admins demoting each other at once cannot both pass the last-admin check.
        await PlatformDb.ExecuteAsync(connection, tx, "select 1 from cp.platform_users where role = 'platform_admin' and not is_deleted order by id for update", cancellationToken).ConfigureAwait(false);
        var target = await PlatformDb.GetForUpdateAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, action, null, new { user = userId, error = PlatformErrors.NotFound }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return PlatformAdminResult.Missing;
        }

        string? error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : target.Id == caller.UserId ? PlatformErrors.Self
            : await change(connection, tx, target, clock.UtcNow).ConfigureAwait(false);
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, action, null, new { user = target.Id, error }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return PlatformAdminResult.Refused(error);
        }

        await PlatformAudit.WriteAsync(connection, tx, clock, caller.UserId, action, null, new { change = details(target), reason = reason!.Trim() }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var row = (await RowsAsync(connection, tx, target.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false))[0];
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAdminResult(true, User: row);
    }

    private async Task<PlatformAdminResult> RefuseAsync(NpgsqlConnection connection, NpgsqlTransaction tx, PlatformCaller caller, string action, Guid? target, string error, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, action, null, new { user = target, error }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return PlatformAdminResult.Refused(error);
    }

    /// <summary>True when no other active platform admin can sign in (activated, with an authenticator).</summary>
    private static async Task<bool> IsLastAdminAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid excluding, CancellationToken cancellationToken) =>
        !await PlatformDb.ScalarAsync<bool>(connection, tx, """
            select exists (select 1 from cp.platform_users where role = 'platform_admin' and status = 'active' and mfa_enrolled and not is_deleted and id <> $1)
            """, cancellationToken, excluding).ConfigureAwait(false);

    internal static async Task<PlatformActivation> IssueActivationAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, Guid actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await PlatformDb.ExpireTokensAsync(connection, tx, userId, PlatformSignIn.ActivationPurpose, actor, now, cancellationToken).ConfigureAwait(false);
        var lifetime = TimeSpan.FromHours(PlatformSignInPolicy.ActivationHours);
        var token = await PlatformDb.IssueTokenAsync(connection, tx, userId, PlatformSignIn.ActivationPurpose, lifetime, actor, now, cancellationToken).ConfigureAwait(false);
        return new PlatformActivation(userId, token, now + lifetime);
    }

    private static Task<List<PlatformUserRow>> RowsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid? id, DateTimeOffset now, CancellationToken cancellationToken) =>
        PlatformDb.ReadAsync(connection, tx, """
            select u.id, u.email, u.display_name, u.role, u.status, u.mfa_enrolled and c.platform_user_id is not null,
                   coalesce(c.locked_until > $2, false),
                   (select max(s.issued_at) from cp.platform_sessions s where s.platform_user_id = u.id), u.created_at
            from cp.platform_users u left join cp.platform_credentials c on c.platform_user_id = u.id
            where not u.is_deleted and ($1::uuid is null or u.id = $1)
            order by u.email
            """, r => new PlatformUserRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6),
                r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8)), cancellationToken, id, now);

    private static string? Like(string? prefix) =>
        string.IsNullOrWhiteSpace(prefix) ? null : prefix.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}

/// <summary>A plausible e-mail address for a platform user (one @, a dot in the domain, no spaces, at most 254 characters).</summary>
public static class PlatformEmails
{
    public static bool IsValid(string? email) =>
        email is { Length: > 3 and <= 254 } && email.IndexOf('@', StringComparison.Ordinal) is var at && at > 0 && at == email.LastIndexOf('@')
        && email.IndexOf('.', at) > at + 1 && !email.EndsWith('.') && !email.Any(char.IsWhiteSpace);
}
