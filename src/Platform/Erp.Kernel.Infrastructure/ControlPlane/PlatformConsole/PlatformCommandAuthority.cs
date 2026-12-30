using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.BuildingBlocks.Application.Tenancy;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// The migrator's operator commands under the console's rules (slice S1.17 Build item 5, ruling Q5, R-037): a command that
/// changes customers or entitlements names its platform user with <c>--as</c> and a current authenticator code of that
/// person with <c>--code</c>; the person must be active, activated, not locked, and their role must allow the command.
/// The code is checked against the same tables as the console (a code is used once; a wrong one counts towards the lock).
/// Every attempt is in cp.platform_audit (action <c>platform.cli</c>). Host-only commands (migrate, cluster add, signing-key
/// add and the other set-up commands) stay as they are: they run before any platform user can sign in.
/// </summary>
public sealed class PlatformCommandAuthority(ControlPlaneOptions options, ISecretStore secrets, IClock clock)
{
    public async Task<PlatformActor> AuthorizeAsync(string? email, string? code, string permission, string command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var request = PlatformRequestInfo.CommandLine;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;

        async Task<PlatformActor> RefuseAsync(Guid? userId, string outcome, string reason, string message)
        {
            await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform.cli", null, new { command, permission, email, reason }, outcome, null, null, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(message);
        }

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code))
        {
            return await RefuseAsync(null, PlatformAudit.Failed, "missing", $"'{command}' changes customers or entitlements: give --as <your platform e-mail> and --code <your authenticator's current code>.").ConfigureAwait(false);
        }

        var encryptor = await PlatformFieldKey.LoadAsync(secrets, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The platform field key is missing; run `migrate` first.");
        var account = await PlatformDb.FindByEmailForUpdateAsync(connection, tx, email, cancellationToken).ConfigureAwait(false);
        const string NotAccepted = "--as and --code were not accepted (unknown, disabled, locked or not activated platform user, or a wrong or already used code).";
        if (account is not { Status: "active", MfaEnrolled: true, PasswordHash: not null })
        {
            return await RefuseAsync(account?.Id, PlatformAudit.Failed, account is null ? "unknown" : "not_active", NotAccepted).ConfigureAwait(false);
        }

        if (account.LockedUntil is { } until && until > now)
        {
            return await RefuseAsync(account.Id, PlatformAudit.Failed, "locked", NotAccepted).ConfigureAwait(false);
        }

        if (account.LockedUntil is not null)
        {
            await PlatformDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false); // the lock has ended: a fresh count (review finding 5)
        }

        if (!await PlatformDb.VerifyCodeAsync(connection, tx, encryptor, account.Id, code.Trim(), now, cancellationToken).ConfigureAwait(false))
        {
            if (await PlatformDb.CountFailureAsync(connection, tx, account.Id, now, cancellationToken).ConfigureAwait(false))
            {
                await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.locked", null, new { minutes = PlatformSignInPolicy.Password.LockoutMinutes }, PlatformAudit.Success, null, null, cancellationToken).ConfigureAwait(false);
            }

            return await RefuseAsync(account.Id, PlatformAudit.Failed, "bad_code", NotAccepted).ConfigureAwait(false);
        }

        if (!PlatformRoles.Allows(account.Role, permission))
        {
            await PlatformDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false);
            return await RefuseAsync(account.Id, PlatformAudit.Refused, "role", $"{account.Email} has the platform role {account.Role}, which may not run '{command}' (needs {permission}).").ConfigureAwait(false);
        }

        await PlatformDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.cli", null, new { command, permission }, PlatformAudit.Success, null, null, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformActor(account.Id, account.Email, account.Role);
    }

    /// <summary>
    /// Host-only (slice S1.17 Build item 2): an activation link for a platform admin. Without <paramref name="recoverReason"/> it is issued
    /// only while no platform admin can sign in (the first one after <c>migrate</c>), or for an admin <c>migrate</c> made who never activated: the second one of an
    /// installation, whose colleague may already have signed in (G31, R-3471). With a reason it is the recovery of an admin who has
    /// lost their authenticator or password (S1.17a review finding 3), allowed even while other admins can sign in: host access with the
    /// secret-store key is already the root of trust (R-100). Either way the admin's password, authenticators and sessions are removed
    /// first; the link works once, for 72 hours; the audit row says which form was used and why.
    /// </summary>
    public async Task<PlatformActivation> IssueAdminLinkAsync(string email, string? recoverReason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        if (recoverReason is not null && (string.IsNullOrWhiteSpace(recoverReason) || recoverReason.Length > 500))
        {
            throw new ArgumentException("--reason is required with --recover (it is kept in the platform audit).");
        }

        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(connection, tx, "select 1 from cp.platform_users where role = 'platform_admin' and not is_deleted order by id for update", cancellationToken).ConfigureAwait(false);
        var account = await PlatformDb.FindByEmailForUpdateAsync(connection, tx, email, cancellationToken).ConfigureAwait(false);
        if (account is not { Status: "active", Role: PlatformRoles.PlatformAdmin })
        {
            throw new InvalidOperationException($"{email} is not an active platform admin.");
        }

        // Made by migrate (an account of the console names the person who added it) and never activated: no password and no authenticator, not even a removed one.
        var waiting = await PlatformDb.ScalarAsync<bool>(connection, tx, """
            select exists (select 1 from cp.platform_users u where u.id = $1 and u.created_by = u.id and not u.mfa_enrolled
                             and not exists (select 1 from cp.platform_credentials c where c.platform_user_id = u.id)
                             and not exists (select 1 from cp.platform_mfa_devices d where d.platform_user_id = u.id and d.status <> 'pending'))
            """, cancellationToken, account.Id).ConfigureAwait(false);
        if (recoverReason is null && !waiting
            && await PlatformDb.ScalarAsync<bool>(connection, tx, "select exists (select 1 from cp.platform_users where role = 'platform_admin' and status = 'active' and mfa_enrolled and not is_deleted)", cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A platform admin can already sign in; they issue links from the console (Platform users, \"Reset sign-in\"). To recover an admin who lost their authenticator, add --recover --reason <text>.");
        }

        var now = clock.UtcNow;
        await PlatformDb.ExecuteAsync(connection, tx, "delete from cp.platform_credentials where platform_user_id = $1", cancellationToken, account.Id).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_mfa_devices set status = 'revoked', updated_at = $2, updated_by = $1, row_version = row_version + 1 where platform_user_id = $1 and status <> 'revoked'",
            cancellationToken, account.Id, now).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_users set mfa_enrolled = false, updated_at = $2, updated_by = $1, row_version = row_version + 1 where id = $1",
            cancellationToken, account.Id, now).ConfigureAwait(false);
        await PlatformDb.RevokeAllSessionsAsync(connection, tx, account.Id, "sign_in_reset", now, cancellationToken).ConfigureAwait(false);
        var activation = await PlatformUsers.IssueActivationAsync(connection, tx, account.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.admin_link", null,
            new { user = account.Id, source = "migrator", recover = recoverReason is not null, reason = recoverReason?.Trim() }, PlatformAudit.Success, null, null, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return activation;
    }
}
