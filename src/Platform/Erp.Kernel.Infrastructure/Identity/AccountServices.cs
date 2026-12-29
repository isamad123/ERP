using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Domain.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>Self-service of the signed-in user (FR-ADM-USR-10: password, sessions, MFA devices; API only in S1.05).</summary>
public sealed class AccountService(
    ITenantConnectionProvider database,
    ITenantContext tenant,
    IClock clock,
    IPasswordHasher hasher,
    IFieldEncryptorProvider encryptors,
    Notifications.NotificationCatalog catalog) : IAccountService
{
    public const string CurrentPasswordWrong = "errors.password.current_wrong";

    public async Task<IReadOnlyList<string>> ChangePasswordAsync(Guid userId, Guid currentSessionId, string? currentPassword, string? newPassword, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (account is not { HasCredential: true, Status: UserStatuses.Active } || string.IsNullOrEmpty(currentPassword) || !hasher.Verify(currentPassword, account.PasswordHash!, account.HashAlgorithm!, out _))
        {
            if (account is { HasCredential: true })
            {
                // A wrong current password counts like a failed sign-in (review finding 4).
                await Lockouts.CountFailureAsync(connection, tx, userId, policy, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return [CurrentPasswordWrong];
        }

        var errors = await Passwords.ValidateNewAsync(connection, tx, userId, newPassword, policy.Password, hasher, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return errors;
        }

        await IdentityDb.SetPasswordAsync(connection, tx, userId, hasher.Hash(newPassword!), hasher.Algorithm, userId, now, cancellationToken).ConfigureAwait(false);
        var ended = await IdentityDb.RevokeOtherSessionsAsync(connection, tx, userId, currentSessionId, "password_changed", now, cancellationToken).ConfigureAwait(false);
        await TrustedDevices.RevokeAllAsync(connection, tx, userId, TrustedDevices.PasswordChanged, userId, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.PasswordChanged, userId, userId, now, new { reason = "self", sessions_revoked = ended }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [];
    }

    public async Task<IReadOnlyList<SessionView>> ListSessionsAsync(Guid userId, Guid currentSessionId, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var policy = await IdentitySettings.ReadAsync(connection, null, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return await IdentityDb.LiveSessionsAsync(connection, null, userId, currentSessionId, TimeSpan.FromMinutes(policy.Session.IdleMinutes), clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var revoked = await IdentityDb.RevokeSessionAsync(connection, tx, sessionId, userId, "self_revoked", now, cancellationToken).ConfigureAwait(false) == 1;
        if (revoked)
        {
            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.SessionsRevoked, userId, userId, now, new { reason = "self_revoked", session = sessionId, device = await IdentityDb.DeviceOfSessionAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false) }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return revoked;
    }

    public async Task<IReadOnlyList<TrustedDeviceView>> ListTrustedDevicesAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var policy = await IdentitySettings.ReadAsync(connection, null, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return await TrustedDevices.ListAsync(connection, userId, policy.RememberDeviceDays, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveTrustedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var removed = await TrustedDevices.RemoveAsync(connection, tx, userId, deviceId, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task<IReadOnlyList<MfaDeviceView>> ListMfaDevicesAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(connection, null,
            "select id, kind, label, status, created_at, last_used_at from iam.mfa_devices where user_id = $1 and status <> 'revoked' order by created_at, id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<MfaDeviceView>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new MfaDeviceView(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return list;
    }

    public async Task<MfaEnrolment> StartMfaEnrolmentAsync(Guid userId, string? label, string? kind, Reauthentication proof, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await ReauthenticateAsync(connection, tx, userId, proof, now, cancellationToken).ConfigureAwait(false);
        var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        MfaEnrolment enrolment;
        if (kind == MfaKinds.Email)
        {
            // The e-mail factor (slice S1.11b2, CR-009), when the customer allows it; its first code goes to the person's address.
            var policy = await IdentitySettings.ReadAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
            if (!policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal))
            {
                throw new MfaRequestRefusedException(MfaRequestRefusedException.MethodNotAllowed);
            }

            enrolment = await MfaEnrolments.StartEmailAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false);
            if (!await IdentityEmailService.EmailCodeForAsync(connection, tx, catalog, encryptor, userId, EmailCodes.SignIn, enrolment.DeviceId, IdentityMail.SignInCode, policy, now, cancellationToken).ConfigureAwait(false))
            {
                throw new MfaRequestRefusedException(MfaRequestRefusedException.TooManyCodes);
            }

            enrolment = enrolment with { EmailCodeSent = true };
        }
        else if (kind is null or MfaKinds.Totp)
        {
            enrolment = await MfaEnrolments.StartAsync(connection, tx, account, label, tenant.TenantCode, encryptor, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new MfaRequestRefusedException(MfaRequestRefusedException.MethodNotAllowed);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return enrolment;
    }

    public async Task<IReadOnlyList<string>?> ConfirmMfaEnrolmentAsync(Guid userId, Guid deviceId, string? code, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        var codes = await MfaEnrolments.ConfirmAsync(connection, tx, userId, deviceId, code, policy, encryptor, hasher, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return codes;
    }

    public async Task<bool> RemoveMfaDeviceAsync(Guid userId, Guid deviceId, Reauthentication proof, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ReauthenticateAsync(connection, tx, userId, proof, now, cancellationToken).ConfigureAwait(false);
        var removed = await IdentityDb.ExecuteAsync(connection, tx, """
            update iam.mfa_devices set status = 'revoked', secret = null, updated_at = $3, updated_by = $2, row_version = row_version + 1
            where id = $1 and user_id = $2 and status <> 'revoked'
            """, cancellationToken, deviceId, userId, now).ConfigureAwait(false) == 1;
        if (removed)
        {
            if (!await IdentityDb.HasActiveMfaAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false))
            {
                await IdentityDb.ExecuteAsync(connection, tx, "delete from iam.mfa_recovery_codes where user_id = $1", cancellationToken, userId).ConfigureAwait(false);
            }

            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.MfaRemoved, userId, userId, now, new { device = deviceId }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(Guid userId, Reauthentication proof, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await IdentityDb.HasActiveMfaAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await ReauthenticateAsync(connection, tx, userId, proof, now, cancellationToken).ConfigureAwait(false);
        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var codes = await IdentityDb.NewRecoveryCodesAsync(connection, tx, userId, policy.Mfa.RecoveryCodeCount, hasher, userId, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.RecoveryCodesRegenerated, userId, userId, now, new { count = codes.Count }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return codes;
    }

    public async Task<StepUpResult> StepUpAsync(Guid userId, Guid sessionId, Reauthentication proof, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Only a live device-bound session steps up (slice S1.61a Build item 3): a browser keeps the Release 1.0 rules and is refused before any proof is counted.
        var deviceId = await IdentityDb.ScalarAsync<Guid?>(connection, tx, "select device_id from iam.sessions where id = $1 and user_id = $2 and revoked_at is null and expires_at > $3", // no lock yet: user before session (S1.05 finding 3)
            cancellationToken, sessionId, userId, now).ConfigureAwait(false);
        if (deviceId is not { } device)
        {
            throw new DeviceRequestException(400, DeviceRefusals.StepUpNotMobile);
        }

        await ReauthenticateAsync(connection, tx, userId, proof, now, cancellationToken).ConfigureAwait(false);
        var settings = await DeviceSettings.ReadAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
        if (await IdentityDb.ExecuteAsync(connection, tx, "update iam.sessions set step_up_at = $2 where id = $1 and revoked_at is null", cancellationToken, sessionId, now).ConfigureAwait(false) != 1)
        {
            throw new DeviceRequestException(401, DeviceRefusals.SessionEnded); // ended while the proof was checked
        }

        await MobileDevices.RaiseAsync(connection, tx, MobileDevices.StepUpGranted, device, userId, userId, now, new { user = userId, session = sessionId, minutes = settings.StepUpMinutes }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new StepUpResult(now.AddMinutes(settings.StepUpMinutes), settings.StepUpActions);
    }

    /// <summary>
    /// Proves the person is present (review finding 4): a current authenticator code when one is given, otherwise the
    /// current password. A wrong or missing proof counts towards lockout, is committed, and raises
    /// <see cref="ReauthenticationFailedException"/>; the rest of the action does not run.
    /// </summary>
    private async Task<UserAccount> ReauthenticateAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, Reauthentication proof, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false)
            ?? throw new ReauthenticationFailedException();
        var ok = false;
        if (account is { Status: UserStatuses.Active, HasCredential: true })
        {
            if (!string.IsNullOrWhiteSpace(proof.Code))
            {
                var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
                foreach (var device in await IdentityDb.MfaDevicesAsync(connection, tx, userId, "active", cancellationToken).ConfigureAwait(false))
                {
                    var step = Totp.Verify(encryptor.Decrypt(device.Secret, IdentityDb.MfaSecretPurpose), proof.Code, now, device.LastUsedAt is { } used ? Totp.StepAt(used) : null);
                    if (step is { } accepted && await IdentityDb.MarkMfaUsedAsync(connection, tx, device.Id, accepted, userId, now, null, cancellationToken).ConfigureAwait(false))
                    {
                        ok = true;
                        break;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(proof.CurrentPassword))
            {
                ok = hasher.Verify(proof.CurrentPassword, account.PasswordHash!, account.HashAlgorithm!, out _);
            }
        }

        if (!ok)
        {
            if (account.HasCredential)
            {
                var policy = await IdentitySettings.ReadAsync(connection, tx, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Lockouts.CountFailureAsync(connection, tx, userId, policy, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            throw new ReauthenticationFailedException();
        }

        return account;
    }
}

/// <summary>
/// Administrator actions on users (FR-ADM-USR-03, FR-ADM-USR-05; rulings P2 to P4). Each action raises a domain event
/// with the acting administrator (ruling Q4). System users and other customers' users are never found.
/// What gives somebody the account or shuts them out of it (status, the second step) needs the right for every company the account's roles reach (S1.94, R-2982); unlocking gives nobody the account and stays with the permission (R-2984).
/// </summary>
public sealed class UserAdministrationService(ITenantConnectionProvider database, IClock clock, ICurrentActor actor, ILimitGuard limits, ICallerAccess caller, Notifications.NotificationCatalog catalog) : IUserAdministrationService
{
    public const string NotLocked = "errors.user.not_locked";
    public const string NoPassword = "errors.user.no_password";
    public const string ReasonRequired = "errors.user.reason_required";
    public const string TransitionNotAllowed = "errors.user.transition_not_allowed";

    public Task<AdminResult> UnlockAsync(Guid userId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(userId, Contracts.Identity.IdentityPermissions.Unlock, async (c, tx, account, by, now) =>
        {
            if (account.Status != UserStatuses.Locked)
            {
                return new AdminResult(AdminOutcome.Invalid, NotLocked);
            }

            if (await AccountEnd.HasPassedAsync(c, tx, account, now, cancellationToken).ConfigureAwait(false))
            {
                return new AdminResult(AdminOutcome.Invalid, AccountEnd.Ended); // S1.94b
            }

            await IdentityDb.SetStatusAsync(c, tx, userId, UserStatuses.Active, by, now, cancellationToken).ConfigureAwait(false);
            await IdentityDb.SetFailuresAsync(c, tx, userId, 0, null, cancellationToken).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.UserUnlocked, userId, by, now, new { automatic = false, reason }, cancellationToken).ConfigureAwait(false);
            return AdminResult.Done;
        }, cancellationToken);

    public Task<AdminResult> ForcePasswordChangeAsync(Guid userId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(userId, Contracts.Identity.IdentityPermissions.ForcePasswordChange, async (c, tx, account, by, now) =>
        {
            if (!account.HasCredential)
            {
                return new AdminResult(AdminOutcome.Invalid, NoPassword);
            }

            await IdentityDb.ExecuteAsync(c, tx, "update iam.user_credentials set must_change = true where user_id = $1", cancellationToken, userId).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.PasswordChangeForced, userId, by, now, new { reason }, cancellationToken).ConfigureAwait(false);
            return AdminResult.Done;
        }, cancellationToken);

    public Task<AdminResult> ResetMfaAsync(Guid userId, string? reason, CancellationToken cancellationToken) =>
        CoveredAsync(userId, Contracts.Identity.IdentityPermissions.ResetMfa, async (c, tx, account, by, now) =>
        {
            var devices = await IdentityDb.ExecuteAsync(c, tx, """
                update iam.mfa_devices set status = 'revoked', secret = null, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where user_id = $1 and status <> 'revoked'
                """, cancellationToken, userId, now, by).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, tx, "delete from iam.mfa_recovery_codes where user_id = $1", cancellationToken, userId).ConfigureAwait(false);
            await TrustedDevices.RevokeAllAsync(c, tx, userId, TrustedDevices.MfaReset, by, now, cancellationToken).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.MfaReset, userId, by, now, new { devices, reason }, cancellationToken).ConfigureAwait(false);
            return AdminResult.Done;
        }, cancellationToken);

    public Task<AdminResult> RevokeSessionsAsync(Guid userId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(userId, Contracts.Identity.IdentityPermissions.RevokeSessions, async (c, tx, account, by, now) =>
        {
            var count = await IdentityDb.RevokeAllSessionsAsync(c, tx, userId, "admin", now, cancellationToken).ConfigureAwait(false);
            await TrustedDevices.RevokeAllAsync(c, tx, userId, TrustedDevices.SessionsRevoked, by, now, cancellationToken).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.SessionsRevoked, userId, by, now, new { reason = reason ?? "admin", count }, cancellationToken).ConfigureAwait(false);
            return AdminResult.Done;
        }, cancellationToken);

    public Task<AdminResult> ChangeStatusAsync(Guid userId, string? status, string? reason, CancellationToken cancellationToken) =>
        CoveredAsync(userId, Contracts.Identity.IdentityPermissions.ChangeStatus, async (c, tx, account, by, now) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return new AdminResult(AdminOutcome.Invalid, ReasonRequired);
            }

            if (status is null || !UserStatuses.AdminMayChange(account.Status, status))
            {
                return new AdminResult(AdminOutcome.Invalid, TransitionNotAllowed);
            }

            if (status == UserStatuses.Active && await AccountEnd.HasPassedAsync(c, tx, account, now, cancellationToken).ConfigureAwait(false))
            {
                return new AdminResult(AdminOutcome.Invalid, AccountEnd.Ended); // S1.94b: a later date first, else the job disables it again
            }

            // Named users (FR-KRN-IAM-18, FR-ADM-USR-08; slice S1.09b): a user who already holds a seat (locked) keeps it.
            if (status == UserStatuses.Active)
            {
                await limits.TakeAsync(LimitKeys.NamedUsers, tx, userId, cancellationToken).ConfigureAwait(false);
            }

            // The last tenant admin cannot be disabled or archived (spec 02 BR; slice S1.06 item 9).
            var admins = await Access.TenantAdminGuard.CountAsync(c, tx, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            var decides = status is UserStatuses.Locked or UserStatuses.Disabled or UserStatuses.Archived
                && (await Access.SecondPerson.OthersAsync(c, tx, by, Access.SecondPerson.OfSettings, [], now, cancellationToken, await Access.SecondPerson.SinceAsync(c, tx, now, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false)).Contains(userId);
            await IdentityDb.SetStatusAsync(c, tx, userId, status, by, now, cancellationToken).ConfigureAwait(false);
            if (await Access.TenantAdminGuard.RemovedLastAsync(c, tx, admins, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false))
            {
                return new AdminResult(AdminOutcome.Invalid, Access.TenantAdminGuard.LastAdmin);
            }

            if (account.HasCredential && status is UserStatuses.Active or UserStatuses.Locked)
            {
                // Unlocking clears the failure count; an administrator's lock has no end time (ruling P3).
                await IdentityDb.SetFailuresAsync(c, tx, userId, status == UserStatuses.Active ? 0 : account.FailedAttempts, null, cancellationToken).ConfigureAwait(false);
            }

            // Deprovisioning revokes every phone with the wipe command (slice S1.61a Build item 4, OFF-12); a lock only ends the sessions. The phones go first, so
            // their sessions are ended by the revoke and can learn of the wipe (review S1.61a M3).
            var phoneSessions = status is UserStatuses.Disabled or UserStatuses.Archived
                ? await MobileDevices.RevokeAllAsync(c, tx, userId, "user_" + status, by, now, cancellationToken).ConfigureAwait(false)
                : 0;
            var revoked = phoneSessions + (UserStatuses.RevokesSessions(status)
                ? await IdentityDb.RevokeAllSessionsAsync(c, tx, userId, "status_" + status, now, cancellationToken).ConfigureAwait(false)
                : 0);
            if (UserStatuses.RevokesSessions(status))
            {
                // A status that ends the sessions also ends remembered browsers (slice S1.12a, ruling Q4: revoked sessions).
                await TrustedDevices.RevokeAllAsync(c, tx, userId, TrustedDevices.SessionsRevoked, by, now, cancellationToken).ConfigureAwait(false);
            }

            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.UserStatusChanged, userId, by, now, new { from = account.Status, to = status, reason, sessions_revoked = revoked }, cancellationToken).ConfigureAwait(false);

            // R-3773: whoever decides over security settings with somebody else hears that their account was closed.
            if (decides)
            {
                await IdentityMail.QueueAsync(c, tx, catalog, null, userId, IdentityMail.AccountClosed, new { }, new Dictionary<string, string>(), now, cancellationToken).ConfigureAwait(false);
            }

            // FR-ADM-USR-03 (slice S1.10b ruling P7): a user who can no longer approve may still hold approval tasks. The
            // number is filled in by the endpoint from the caller's own list of that user's tasks (IWorkflowMonitor), so it
            // never counts tasks the caller cannot see or reassign (S1.10b review finding 7).
            if (status is UserStatuses.Disabled or UserStatuses.Archived)
            {
                return new AdminResult(AdminOutcome.Done, null, 0);
            }

            return AdminResult.Done;
        }, cancellationToken);

    public async Task<IReadOnlyList<SessionView>?> ListSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await Access.PeopleReach.SeesAsync(connection, tx, caller, Contracts.Identity.IdentityPermissions.ReadSessions, userId, actor.UserId, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var sessions = await IdentityDb.LiveSessionsAsync(connection, tx, userId, null, TimeSpan.FromMinutes(policy.Session.IdleMinutes), clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return sessions;
    }

    /// <summary>As <see cref="RunAsync"/>, for a caller whose right covers every company the account's roles reach (R-2982).</summary>
    private Task<AdminResult> CoveredAsync(Guid userId, string permission, Func<NpgsqlConnection, NpgsqlTransaction, UserAccount, Guid, DateTimeOffset, Task<AdminResult>> action, CancellationToken cancellationToken) =>
        RunAsync(userId, permission, async (c, tx, account, by, now) =>
            await (await Access.AccountReach.OfAsync(c, tx, userId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false)).CoveredByAsync(caller, permission, cancellationToken).ConfigureAwait(false)
                ? await action(c, tx, account, by, now).ConfigureAwait(false)
                : new AdminResult(AdminOutcome.Forbidden, Access.AccountReach.NotCovered), cancellationToken);

    /// <summary>One action on a person the caller's right for it covers (<see cref="Access.PeopleReach"/>, R-3345); for anybody else there is no such person.</summary>
    private async Task<AdminResult> RunAsync(Guid userId, string permission, Func<NpgsqlConnection, NpgsqlTransaction, UserAccount, Guid, DateTimeOffset, Task<AdminResult>> action, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (account is null || !await Access.PeopleReach.SeesAsync(connection, tx, caller, permission, userId, by, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false))
        {
            return AdminResult.NotFound;
        }

        var result = await action(connection, tx, account, by, now).ConfigureAwait(false);
        if (result.Outcome == AdminOutcome.Done)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>
/// Activation links for invited users (slice S1.05 build item 8; ruling Q6). Used by the operator CLI for the first
/// tenant administrator; e-mail delivery comes with S1.11. A new link ends any earlier unused one.
/// </summary>
public static class ActivationTokens
{
    public static async Task<ActivationToken?> IssueAsync(NpgsqlConnection connection, Guid userId, Guid actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = await IdentityDb.GetAccountAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (account is not { Status: UserStatuses.Invited })
        {
            return null;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExpireTokensAsync(connection, tx, userId, IdentityDb.Activation, actor, now, cancellationToken).ConfigureAwait(false);
        var token = await IdentityDb.IssueTokenAsync(connection, tx, userId, IdentityDb.Activation, policy.ActivationTokenLifetime, actor, now, cancellationToken).ConfigureAwait(false);
        var expires = now + policy.ActivationTokenLifetime;
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.ActivationTokenIssued, userId, actor, now, new { expires_at = expires }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ActivationToken(token, expires);
    }

    /// <summary>The invited first tenant administrator (role <c>tenant_admin</c>), oldest first; null when none is waiting.</summary>
    public static Task<Guid?> FirstInvitedAdminAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        IdentityDb.ScalarAsync<Guid?>(connection, null, """
            select u.id from iam.users u
            join iam.user_roles ur on ur.user_id = u.id
            join iam.roles r on r.id = ur.role_id and r.code = 'tenant_admin'
            where u.status = 'invited' and not u.is_deleted and not u.is_system
            order by u.created_at, u.id
            limit 1
            """, cancellationToken);
}
