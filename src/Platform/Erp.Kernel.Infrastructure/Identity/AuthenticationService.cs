using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// Sign-in for the customer bound by host name (FR-KRN-IAM-01, 02, 04; slice S1.05 build items 3 to 5 and 8).
/// Every failure before the password is proven answers the same <see cref="AuthResult.Failed"/> after the same
/// Argon2id work, whether the user is unknown, the password wrong, or the account disabled or locked (ruling P5).
/// Order of steps after the password: second factor (if a device is enrolled) → required password change →
/// required MFA enrolment (after the grace period) → session.
/// <para>Slice S1.11b2: the second factor may be a code sent by e-mail (CR-009) when the customer allows it; an authenticator
/// enrolled at sign-in after the grace period also needs a code e-mailed to the person (R-003).</para>
/// </summary>
public sealed class AuthenticationService(
    ITenantConnectionProvider database,
    ITenantContext tenant,
    IClock clock,
    IPasswordHasher hasher,
    IAccessTokenIssuer issuer,
    IFieldEncryptorProvider encryptors,
    ILimitGuard limits,
    Notifications.NotificationCatalog catalog,
    ILicensedFeatures licensed) : IAuthenticationService
{
    private const int MaxLoginLength = 320;
    private const int MaxPasswordLength = 1024;

    private static readonly Lock DummyGate = new();
    private static string? dummyHash;

    public async Task<AuthResult> SignInAsync(string? login, string? password, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password) || login.Length > MaxLoginLength || password.Length > MaxPasswordLength)
        {
            // Malformed attempts are recorded too (every attempt is written, S1.05 review finding 9).
            return await FailAsync(connection, tx, login ?? string.Empty, "bad_password", client, now, cancellationToken).ConfigureAwait(false);
        }

        // A mobile sign-in (slice S1.61a): the phone's details, the licence and the app's version are checked before the password, since they say
        // nothing about the account; a refusal here costs no password try.
        if (client.Device is not null && await DevicePrecheckAsync(connection, tx, client.Device, null, now, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await IdentityDb.FindForSignInAsync(connection, tx, login.Trim(), cancellationToken).ConfigureAwait(false);

        // The same work on every path (policy read, one Argon2id check, one credential statement), so an unknown user
        // takes about as long as a known one (slice build item 3, review finding 9).
        var policy = await IdentitySettings.ReadAsync(connection, tx, account?.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (account is null || !account.HasCredential)
        {
            hasher.Verify(password, DummyHash(), hasher.Algorithm, out _);
            await IdentityDb.ExecuteAsync(connection, tx, "update iam.user_credentials set failed_attempts = failed_attempts where false", cancellationToken).ConfigureAwait(false);
            return await FailAsync(connection, tx, login, "bad_password", client, now, cancellationToken).ConfigureAwait(false);
        }

        var ok = hasher.Verify(password, account.PasswordHash!, account.HashAlgorithm!, out var needsRehash);
        if (account.Status is not (UserStatuses.Active or UserStatuses.Locked) || await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false))
        {
            return await FailAsync(connection, tx, login, "disabled", client, now, cancellationToken).ConfigureAwait(false);
        }

        if (account.Status == UserStatuses.Locked)
        {
            if (account.LockedUntil is not { } until || until > now)
            {
                return await FailAsync(connection, tx, login, "locked", client, now, cancellationToken).ConfigureAwait(false);
            }

            // The automatic lock has ended (ruling P3): the account is active again, with a fresh failure count.
            await IdentityDb.SetStatusAsync(connection, tx, account.Id, UserStatuses.Active, account.Id, now, cancellationToken).ConfigureAwait(false);
            await IdentityDb.SetFailuresAsync(connection, tx, account.Id, 0, null, cancellationToken).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.UserUnlocked, account.Id, account.Id, now, new { automatic = true }, cancellationToken).ConfigureAwait(false);
            account = account with { Status = UserStatuses.Active, FailedAttempts = 0, LockedUntil = null };
        }

        if (!ok)
        {
            await CountFailureAsync(connection, tx, account, policy, now, cancellationToken).ConfigureAwait(false);
            return await FailAsync(connection, tx, login, "bad_password", client, now, cancellationToken).ConfigureAwait(false);
        }

        if (needsRehash)
        {
            await IdentityDb.RehashAsync(connection, tx, account.Id, hasher.Hash(password), hasher.Algorithm, cancellationToken).ConfigureAwait(false);
        }

        // The failure count is NOT reset here: only issuing a session resets it (ContinueAsync), so a known password
        // cannot be used to wipe failed second-factor guesses (S1.05 review finding 1).
        var result = await ContinueAsync(connection, tx, account, policy, mfaDone: false, client, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<AuthResult> CompleteMfaAsync(string? challengeToken, string? code, string? recoveryCode, bool rememberDevice, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (token, account) = await ChallengeAsync(connection, tx, challengeToken, IdentityDb.MfaChallenge, now, cancellationToken).ConfigureAwait(false);
        if (token is null || account is null)
        {
            return AuthResult.Failed;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, account.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var ok = false;
        if (!string.IsNullOrWhiteSpace(recoveryCode))
        {
            ok = recoveryCode.Length <= 40 && await IdentityDb.UseRecoveryCodeAsync(connection, tx, account.Id, recoveryCode, hasher, account.Id, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            foreach (var device in await IdentityDb.MfaDevicesAsync(connection, tx, account.Id, "active", cancellationToken).ConfigureAwait(false))
            {
                var secret = encryptor.Decrypt(device.Secret, IdentityDb.MfaSecretPurpose);
                var step = Totp.Verify(secret, code, now, device.LastUsedAt is { } used ? Totp.StepAt(used) : null);
                if (step is { } accepted && await IdentityDb.MarkMfaUsedAsync(connection, tx, device.Id, accepted, account.Id, now, null, cancellationToken).ConfigureAwait(false))
                {
                    ok = true;
                    break;
                }
            }
        }

        // The e-mail factor (slice S1.11b2, CR-009): the code e-mailed for this challenge, while the customer allows the method.
        if (!ok && string.IsNullOrWhiteSpace(recoveryCode) && !string.IsNullOrWhiteSpace(code) && policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal)
            && await IdentityDb.HasActiveEmailFactorAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false))
        {
            var codeKey = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            ok = await EmailCodes.VerifyAsync(connection, tx, codeKey, account.Id, EmailCodes.SignIn, token.Id, code, policy.Email.CodeAttempts, account.Id, now, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                await IdentityDb.ExecuteAsync(connection, tx, "update iam.mfa_devices set last_used_at = $2 where user_id = $1 and kind = 'email' and status = 'active'", cancellationToken, account.Id, now).ConfigureAwait(false);
            }
        }

        if (!ok)
        {
            await CountFailureAsync(connection, tx, account, policy, now, cancellationToken).ConfigureAwait(false);
            return await FailAsync(connection, tx, account.Username, "mfa_failed", client, now, cancellationToken).ConfigureAwait(false);
        }

        await IdentityDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        var result = await ContinueAsync(connection, tx, account, policy, mfaDone: true, client, now, cancellationToken).ConfigureAwait(false);

        // "Remember this device" (slice S1.12a, ruling Q4): only when the customer allows it for this person and the sign-in
        // ends in a session; a further step (required password change) would end the trust again at once.
        if (rememberDevice && policy.RememberDeviceDays > 0 && result.Outcome == AuthOutcome.Tokens)
        {
            var (deviceToken, deviceExpires) = await TrustedDevices.AddAsync(connection, tx, account.Id, policy.RememberDeviceDays, client.UserAgent, now, cancellationToken).ConfigureAwait(false);
            result = result with { TrustedDeviceToken = deviceToken, TrustedDeviceExpiresAt = deviceExpires };
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<AuthResult> ChangeRequiredPasswordAsync(string? challengeToken, string? newPassword, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (token, account) = await ChallengeAsync(connection, tx, challengeToken, IdentityDb.PasswordChange, now, cancellationToken).ConfigureAwait(false);
        if (token is null || account is null)
        {
            return AuthResult.Failed;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, account.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var errors = await Passwords.ValidateNewAsync(connection, tx, account.Id, newPassword, policy.Password, hasher, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return new AuthResult(AuthOutcome.Invalid, Errors: errors);
        }

        await IdentityDb.SetPasswordAsync(connection, tx, account.Id, hasher.Hash(newPassword!), hasher.Algorithm, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        var ended = await IdentityDb.RevokeAllSessionsAsync(connection, tx, account.Id, "password_changed", now, cancellationToken).ConfigureAwait(false);
        await TrustedDevices.RevokeAllAsync(connection, tx, account.Id, TrustedDevices.PasswordChanged, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.PasswordChanged, account.Id, account.Id, now, new { reason = "required", sessions_revoked = ended }, cancellationToken).ConfigureAwait(false);

        // The change token is only issued after the second factor (or when the user has none), so MFA is done here.
        var result = await ContinueAsync(connection, tx, account with { MustChange = false, PasswordChangedAt = now }, policy, mfaDone: true, client, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<MfaEnrolment?> StartRequiredEnrolmentAsync(string? challengeToken, string? kind, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (token, account) = await ChallengeAsync(connection, tx, challengeToken, IdentityDb.MfaEnrolment, now, cancellationToken).ConfigureAwait(false);
        if (token is null || account is null || kind is not (null or MfaKinds.Totp or MfaKinds.Email))
        {
            return null;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, account.Id, now, cancellationToken).ConfigureAwait(false);
        var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        MfaEnrolment enrolment;
        if (kind == MfaKinds.Email)
        {
            if (!policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal))
            {
                return null;
            }

            // The e-mail factor proves the mailbox by itself: its first code goes to the person's address.
            enrolment = await MfaEnrolments.StartEmailAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false);
            if (!await IdentityEmailService.EmailCodeForAsync(connection, tx, catalog, encryptor, account.Id, EmailCodes.SignIn, enrolment.DeviceId, IdentityMail.SignInCode, policy, now, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
        }
        else
        {
            // R-003: a password alone must not add an authenticator after the grace period; a code to the person's mailbox confirms it.
            enrolment = await MfaEnrolments.StartAsync(connection, tx, account, null, tenant.TenantCode, encryptor, now, cancellationToken).ConfigureAwait(false);
            if (!await IdentityEmailService.EmailCodeForAsync(connection, tx, catalog, encryptor, account.Id, EmailCodes.EnrolmentConfirm, enrolment.DeviceId, IdentityMail.EnrolmentCode, policy, now, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return enrolment with { EmailCodeSent = true };
    }

    public async Task<AuthResult> ConfirmRequiredEnrolmentAsync(string? challengeToken, Guid deviceId, string? code, string? emailCode, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (token, account) = await ChallengeAsync(connection, tx, challengeToken, IdentityDb.MfaEnrolment, now, cancellationToken).ConfigureAwait(false);
        if (token is null || account is null)
        {
            return AuthResult.Failed;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, account.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var encryptor = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        var kind = await IdentityDb.ScalarAsync<string?>(connection, tx, "select kind from iam.mfa_devices where id = $1 and user_id = $2 and status = 'pending'", cancellationToken, deviceId, account.Id).ConfigureAwait(false);
        if (kind == MfaKinds.Totp
            && !await EmailCodes.VerifyAsync(connection, tx, encryptor, account.Id, EmailCodes.EnrolmentConfirm, deviceId, emailCode, policy.Email.CodeAttempts, account.Id, now, cancellationToken).ConfigureAwait(false))
        {
            // A wrong e-mailed code counts towards the lockout, like a wrong sign-in code (CR-049 (c); S1.11b2 review finding 7).
            await CountFailureAsync(connection, tx, account, policy, now, cancellationToken).ConfigureAwait(false);
            // R-003: without the code from the person's mailbox the authenticator is not added; the wrong try is kept.
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AuthResult.Invalid(MfaEnrolments.EmailCodeInvalid);
        }

        var codes = await MfaEnrolments.ConfirmAsync(connection, tx, account.Id, deviceId, code, policy, encryptor, hasher, now, cancellationToken).ConfigureAwait(false);
        if (codes is null)
        {
            if (kind == MfaKinds.Totp)
            {
                // A wrong authenticator code: the e-mailed code just checked stays usable for the next try.
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return AuthResult.Invalid(MfaEnrolments.CodeInvalid);
        }

        await IdentityDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        var result = await ContinueAsync(connection, tx, account, policy, mfaDone: true, client, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result with { RecoveryCodes = codes };
    }

    public async Task<AuthResult> RefreshAsync(string? refreshToken, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!SessionTokens.TryParse(refreshToken, out var sessionId))
        {
            return AuthResult.Failed;
        }

        var now = clock.UtcNow;
        var (answer, over) = await RefreshStepAsync(sessionId, refreshToken!, client, now, cancellationToken).ConfigureAwait(false);

        // S1.94b (R-3181): a phone of an account whose last day is over. The account is disabled now, which revokes the phone; asked again, the same token gets the erase
        // order, without waiting for the daily job. The last tenant administrator is not disabled and gets the plain refusal.
        return over is { } user && await UserDisabling.AfterLastDayAsync(database, user, now, cancellationToken).ConfigureAwait(false)
                is null or Contracts.Identity.UserDisableOutcome.Disabled or Contracts.Identity.UserDisableOutcome.AlreadyDisabled
            ? (await RefreshStepAsync(sessionId, refreshToken!, client, now, cancellationToken).ConfigureAwait(false)).Answer
            : answer;
    }

    /// <summary>One attempt at a refresh; <c>Over</c> names the person when a phone proved itself with its current token after the last day of the account.</summary>
    private async Task<(AuthResult Answer, Guid? Over)> RefreshStepAsync(Guid sessionId, string refreshToken, ClientInfo client, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Lock order user → session, as in sign-in and the administrator actions (S1.05 review finding 3).
        if (await IdentityDb.SessionOwnerAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false) is not { } owner)
        {
            return (AuthResult.Failed, null);
        }

        var account = await IdentityDb.GetAccountAsync(connection, tx, owner, cancellationToken).ConfigureAwait(false);
        var session = await IdentityDb.GetSessionAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return (AuthResult.Failed, null);
        }

        if (session.DeviceId is not null && account is { Status: UserStatuses.Active or UserStatuses.Locked } && Matches(session.RefreshTokenHash, OpaqueTokens.Hash(refreshToken))
            && await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false))
        {
            return (AuthResult.Failed, account.Id);
        }

        if (session.RevokedAt is not null)
        {
            // A phone whose session a revoke or block ended learns why from its own current refresh token (slice S1.61a Build item 4): it erases its data
            // and confirms. Any other token, or a session ended otherwise, is a plain failure.
            return (session.DeviceId is { } ended && Matches(session.RefreshTokenHash, OpaqueTokens.Hash(refreshToken))
                ? await EndedDeviceAnswerAsync(connection, tx, ended, session.Id, client.Device?.InstallId, cancellationToken).ConfigureAwait(false)
                : AuthResult.Failed, null);
        }

        async Task<(AuthResult, Guid?)> EndAsync(string reason)
        {
            await IdentityDb.RevokeSessionAsync(connection, tx, session.Id, null, reason, now, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (AuthResult.Failed, null);
        }

        var presented = OpaqueTokens.Hash(refreshToken);
        if (!Matches(session.RefreshTokenHash, presented))
        {
            if (!Matches(session.PreviousRefreshHash, presented))
            {
                return (AuthResult.Failed, null); // a wrong secret is a plain failure; knowing a session id cannot end it (finding 6)
            }

            // The token replaced by the last rotation came back: it may have been stolen, so the session ends (ruling P6, CR-016).
            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.SessionsRevoked, session.UserId, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now, new { reason = "refresh_reuse", session = session.Id, device = session.DeviceId }, cancellationToken).ConfigureAwait(false);
            return await EndAsync("refresh_reuse").ConfigureAwait(false);
        }

        if (now >= session.ExpiresAt)
        {
            return await EndAsync("absolute_timeout").ConfigureAwait(false);
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, session.UserId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var devices = session.DeviceId is null ? null : await DeviceSettings.ReadAsync(connection, tx, session.UserId, now, cancellationToken).ConfigureAwait(false);
        var idleMinutes = devices?.SessionIdleMinutes ?? policy.Session.IdleMinutes; // a phone's session has its own idle limit (slice S1.61a, MOB-26)
        if (now - session.LastSeenAt >= TimeSpan.FromMinutes(idleMinutes))
        {
            return await EndAsync("idle_timeout").ConfigureAwait(false);
        }

        // An automatic lock (it has an end time) stops new sign-ins but does not end open sessions, so a stranger
        // guessing passwords cannot sign the real user out. Every other status but active ends the session.
        if (account is null || !(account.Status == UserStatuses.Active || (account.Status == UserStatuses.Locked && account.LockedUntil is not null)))
        {
            return await EndAsync("user_" + (account?.Status ?? "missing")).ConfigureAwait(false);
        }

        // The account's last day is over (S1.94b); a phone's session was answered above.
        if (await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false))
        {
            return await EndAsync("user_access_ended").ConfigureAwait(false);
        }

        if (account.MustChange || (account.PasswordChangedAt is { } changed && PasswordRules.IsExpired(changed, now, policy.Password)))
        {
            return await EndAsync("password_change_required").ConfigureAwait(false);
        }

        // A device-bound session (slice S1.61a Build items 2, 3 and 5): the phone must still be its own, not revoked or blocked, its app not below the lowest
        // version, the customer still licensed for the mobile apps; what the app reports now is recorded. A phone refused for its app version or a risk signal
        // keeps its session (an updated app refreshes with the same token); the record of the refusal is kept.
        if (session.DeviceId is { } deviceId)
        {
            var refusal = !await licensed.IsLicensedAsync(MobileCodes.Entitlement, cancellationToken).ConfigureAwait(false)
                ? DeviceRefusals.NotLicensed
                : await MobileDevices.CheckAtRefreshAsync(connection, tx, deviceId, session.UserId, client.Device, devices!, now, cancellationToken).ConfigureAwait(false);
            if (refusal == MobileDevices.ReasonDeviceMismatch)
            {
                return await EndAsync(MobileDevices.ReasonDeviceMismatch).ConfigureAwait(false); // another installation, or none named: the session ends (review S1.61a M2)
            }

            if (refusal is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return (AuthResult.DeviceRefused(refusal, refusal == DeviceRefusals.UpdateRequired ? devices!.MinVersion : null), null);
            }
        }

        var refresh = SessionTokens.New(session.Id);
        await IdentityDb.RotateRefreshAsync(connection, tx, session.Id, OpaqueTokens.Hash(refresh), now, cancellationToken).ConfigureAwait(false);
        var (access, expires) = issuer.Issue(session.UserId, tenant.TenantCode, session.Id, now, session.DeviceId, await AccountEnd.MomentAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false));
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (new AuthResult(AuthOutcome.Tokens, new TokenPair(access, expires, refresh, session.Id)) { IdleTimeoutMinutes = idleMinutes }, null);
    }

    public async Task<bool> ConfirmWipeAsync(string? refreshToken, CancellationToken cancellationToken)
    {
        if (!SessionTokens.TryParse(refreshToken, out var sessionId))
        {
            return false;
        }

        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await MobileDevices.ConfirmWipeAsync(connection, tx, sessionId, OpaqueTokens.Hash(refreshToken!), now, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The answer to the current refresh token of a phone's ended session: wipe after a revoke whose wipe is not confirmed, blocked, else a plain failure. The wipe answer goes to a session the revoke
    /// itself ended (review S1.61a M3) and to the phone's last session when the caller also names the installation the phone was registered with (S1.99); from then on that session counts as ended by the
    /// revoke, so the phone confirms the wipe with it. Every other caller gets the plain failure.
    /// </summary>
    private static async Task<AuthResult> EndedDeviceAnswerAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid deviceId, Guid sessionId, string? installId, CancellationToken cancellationToken)
    {
        var install = Domain.Identity.DeviceRules.ValidInstallId(installId) ? OpaqueTokens.Hash(installId!) : string.Empty;
        var state = await IdentityDb.ScalarAsync<string?>(connection, tx, """
            select d.trust_state || case
                when d.wipe_requested_at is null or d.wipe_confirmed_at is not null then ''
                when s.revoked_reason = $4 then ':wipe'
                when d.install_id_hash = $3 and s.revoked_reason <> $5 and not exists (select 1 from iam.sessions later where later.device_id = d.id and (later.issued_at, later.id) > (s.issued_at, s.id)) then ':last'
                else '' end
            from iam.devices d join iam.sessions s on s.device_id = d.id where d.id = $1 and s.id = $2
            """, cancellationToken, deviceId, sessionId, install, MobileDevices.ReasonDeviceRevoked, MobileDevices.ReasonDeviceReplaced).ConfigureAwait(false);
        switch (state)
        {
            case "revoked:last":
                await IdentityDb.ExecuteAsync(connection, tx, "update iam.sessions set revoked_reason = $2 where id = $1", cancellationToken, sessionId, MobileDevices.ReasonDeviceRevoked).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return AuthResult.DeviceRefused(DeviceRefusals.WipeRequired);
            case "revoked:wipe":
                return AuthResult.DeviceRefused(DeviceRefusals.WipeRequired);
            default:
                return state?.Split(':')[0] == DeviceTrustStates.Blocked ? AuthResult.DeviceRefused(DeviceRefusals.Blocked) : AuthResult.Failed;
        }
    }

    /// <summary>
    /// The checks of a phone that need no account (slice S1.61a): usable details, the customer licensed for the mobile apps, and the app not below the
    /// lowest version (FR-KRN-SYN-09, MOB-08). Null when the sign-in may go on.
    /// </summary>
    private async Task<AuthResult?> DevicePrecheckAsync(NpgsqlConnection connection, NpgsqlTransaction tx, MobileDeviceInfo device, Guid? userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!MobileDevices.Valid(device))
        {
            return AuthResult.Invalid(DeviceRefusals.Invalid);
        }

        if (!await licensed.IsLicensedAsync(MobileCodes.Entitlement, cancellationToken).ConfigureAwait(false))
        {
            return AuthResult.DeviceRefused(DeviceRefusals.NotLicensed);
        }

        var settings = await DeviceSettings.ReadAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
        return DeviceRules.Advice(device.AppVersion, settings.MinVersion, settings.CurrentVersion, settings.UpdateMode) == UpdateAdvice.Refused
            ? AuthResult.DeviceRefused(DeviceRefusals.UpdateRequired, settings.MinVersion)
            : null;
    }

    public async Task SignOutAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await IdentityDb.RevokeSessionAsync(connection, tx, sessionId, userId, "sign_out", now, cancellationToken).ConfigureAwait(false) == 1)
        {
            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.SessionsRevoked, userId, userId, now, new { reason = "sign_out", session = sessionId, device = await IdentityDb.DeviceOfSessionAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false) }, cancellationToken).ConfigureAwait(false);
            await Sync.PushTokenRows.EndForSessionAsync(connection, tx, sessionId, Sync.PushTokenRows.SignedOut, userId, now, cancellationToken).ConfigureAwait(false); // S1.61b: a phone's sign-out ends its push tokens
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AuthResult> ActivateAsync(string? activationToken, string? newPassword, ClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = clock.UtcNow;
        await using var connection = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var token = await IdentityDb.FindTokenAsync(connection, tx, activationToken, IdentityDb.Activation, now, cancellationToken).ConfigureAwait(false);
        var account = token is null ? null : await IdentityDb.GetAccountAsync(connection, tx, token.UserId, cancellationToken).ConfigureAwait(false);
        if (token is null || account is null || account.Status != UserStatuses.Invited || await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false))
        {
            return AuthResult.Failed;
        }

        var policy = await IdentitySettings.ReadAsync(connection, tx, account.Id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var errors = PasswordRules.Check(newPassword, policy.Password);
        if (errors.Count > 0)
        {
            return new AuthResult(AuthOutcome.Invalid, Errors: errors);
        }

        // Named users (FR-KRN-IAM-18; slice S1.09b limit guard, ruling Q7): refused at the limit with LimitReachedException.
        await limits.TakeAsync(LimitKeys.NamedUsers, tx, account.Id, cancellationToken).ConfigureAwait(false);

        await IdentityDb.SetPasswordAsync(connection, tx, account.Id, hasher.Hash(newPassword!), hasher.Algorithm, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.SetStatusAsync(connection, tx, account.Id, UserStatuses.Active, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.UserActivated, account.Id, account.Id, now, new { }, cancellationToken).ConfigureAwait(false);
        var activated = account with { Status = UserStatuses.Active, HasCredential = true, MustChange = false, PasswordChangedAt = now, FailedAttempts = 0 };
        var result = await ContinueAsync(connection, tx, activated, policy, mfaDone: false, client, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>The next step after a proven password or factor: another challenge, or a new session.</summary>
    private async Task<AuthResult> ContinueAsync(NpgsqlConnection connection, NpgsqlTransaction tx, UserAccount account, IdentityPolicy policy, bool mfaDone, ClientInfo client, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Which factors the person can use now (slice S1.11b2): the sign-in screen offers "send me a code" for the e-mail
        // factor. An e-mail factor the customer no longer allows does not count, so its owner is asked to enrol a factor
        // instead of being left at a second-factor step nobody can pass (S1.11b2 review finding 9).
        var kinds = await Notifications.NotificationConsumer.ReadAsync(connection, tx, "select distinct kind from iam.mfa_devices where user_id = $1 and status = 'active' order by kind",
            r => r.GetString(0), cancellationToken, account.Id).ConfigureAwait(false);
        List<string> usable = [.. kinds.Where(k => k != MfaKinds.Email || policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal))];
        var hasDevice = usable.Count > 0;

        // A remembered browser (slice S1.12a, ruling Q4) skips the second factor after the proven password, while the
        // customer's setting allows it for this person; every use is a security event.
        if (hasDevice && !mfaDone && await TrustedDevices.UseAsync(connection, tx, account.Id, client.TrustedDeviceToken, policy.RememberDeviceDays, now, cancellationToken).ConfigureAwait(false))
        {
            mfaDone = true;
        }

        if (hasDevice && !mfaDone)
        {
            var challenge = await IdentityDb.IssueTokenAsync(connection, tx, account.Id, IdentityDb.MfaChallenge, policy.ChallengeLifetime, account.Id, now, cancellationToken).ConfigureAwait(false);
            return new AuthResult(AuthOutcome.MfaRequired, ChallengeToken: challenge, MfaMethods: usable) { RememberDeviceDays = policy.RememberDeviceDays };
        }

        if (account.MustChange || (account.PasswordChangedAt is { } changed && PasswordRules.IsExpired(changed, now, policy.Password)))
        {
            var change = await IdentityDb.IssueTokenAsync(connection, tx, account.Id, IdentityDb.PasswordChange, policy.ChallengeLifetime, account.Id, now, cancellationToken).ConfigureAwait(false);
            return new AuthResult(AuthOutcome.PasswordChangeRequired, ChallengeToken: change);
        }

        DateTimeOffset? enrolBy = null;
        if (policy.Mfa.Required && !hasDevice)
        {
            var activatedAt = await IdentityDb.ActivatedAtAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false) ?? now;
            var graceEnd = policy.Mfa.GraceEndsAt(activatedAt);
            if (now >= graceEnd)
            {
                var enrol = await IdentityDb.IssueTokenAsync(connection, tx, account.Id, IdentityDb.MfaEnrolment, policy.ChallengeLifetime, account.Id, now, cancellationToken).ConfigureAwait(false);
                return new AuthResult(AuthOutcome.MfaEnrolmentRequired, ChallengeToken: enrol);
            }

            enrolBy = graceEnd;
        }

        // A mobile sign-in (slice S1.61a Build items 1 to 3; MOB-24, IAM-19): only now, with the password and second factor proven, is the phone found or
        // registered; the session is bound to it and lives by the mobile session settings. A refusal issues no session.
        Guid? deviceId = null;
        var absoluteMinutes = policy.Session.AbsoluteMinutes;
        var idleMinutes = policy.Session.IdleMinutes;
        if (client.Device is { } device)
        {
            if (await DevicePrecheckAsync(connection, tx, device, account.Id, now, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            var settings = await DeviceSettings.ReadAsync(connection, tx, account.Id, now, cancellationToken).ConfigureAwait(false);
            var (bound, refusal) = await MobileDevices.BindAtSignInAsync(connection, tx, account.Id, device, settings, now, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return AuthResult.DeviceRefused(refusal);
            }

            deviceId = bound;
            absoluteMinutes = settings.SessionAbsoluteMinutes;
            idleMinutes = settings.SessionIdleMinutes;
        }

        await IdentityDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false);
        // Concurrent users (FR-ADM-USR-08; ruling Q7, B2): a new session needs a seat unless the user already holds one.
        await limits.TakeAsync(LimitKeys.ConcurrentUsers, tx, account.Id, cancellationToken).ConfigureAwait(false);
        var sessionId = Guid.CreateVersion7(now);
        var refresh = SessionTokens.New(sessionId);
        await IdentityDb.InsertSessionAsync(connection, tx, sessionId, account.Id, now, now.AddMinutes(absoluteMinutes), client, OpaqueTokens.Hash(refresh), cancellationToken, deviceId).ConfigureAwait(false);
        if (deviceId is { } phone)
        {
            await MobileDevices.EndOtherSessionsAsync(connection, tx, phone, sessionId, now, cancellationToken).ConfigureAwait(false);
        }

        await IdentityDb.EnforceConcurrentLimitAsync(connection, tx, account.Id, sessionId, policy.Session.MaxConcurrent, TimeSpan.FromMinutes(policy.Session.IdleMinutes), now, cancellationToken).ConfigureAwait(false);
        // S1.91 (R-2745): at the first sign-in the role's starting language becomes the person's.
        await Views.HomeLayoutStore.ApplyStartingLanguageAsync(connection, tx, account.Id, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(connection, tx, "update iam.users set last_login_at = $2 where id = $1", cancellationToken, account.Id, now).ConfigureAwait(false);
        await IdentityDb.LogAttemptAsync(connection, tx, account.Username, "success", client, account.Id, now, cancellationToken).ConfigureAwait(false);
        var (access, expires) = issuer.Issue(account.Id, tenant.TenantCode, sessionId, now, deviceId, await AccountEnd.MomentAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false));
        return new AuthResult(AuthOutcome.Tokens, new TokenPair(access, expires, refresh, sessionId), MfaEnrolBy: enrolBy) { IdleTimeoutMinutes = idleMinutes };
    }

    /// <summary>A valid challenge token of the purpose and its user, who must still be active.</summary>
    private static async Task<(OneTimeToken? Token, UserAccount? Account)> ChallengeAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string? challengeToken, string purpose, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var token = await IdentityDb.FindTokenAsync(connection, tx, challengeToken, purpose, now, cancellationToken).ConfigureAwait(false);
        var account = token is null ? null : await IdentityDb.GetAccountAsync(connection, tx, token.UserId, cancellationToken).ConfigureAwait(false);
        return account is { Status: UserStatuses.Active, HasCredential: true } && !await AccountEnd.HasPassedAsync(connection, tx, account, now, cancellationToken).ConfigureAwait(false) ? (token, account) : (null, null);
    }

    private static Task CountFailureAsync(NpgsqlConnection connection, NpgsqlTransaction tx, UserAccount account, IdentityPolicy policy, DateTimeOffset now, CancellationToken cancellationToken) =>
        Lockouts.CountFailureAsync(connection, tx, account.Id, policy, now, cancellationToken);

    private static bool Matches(string? storedHash, string presentedHash) =>
        storedHash is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(storedHash), Encoding.ASCII.GetBytes(presentedHash));

    /// <summary>A fixed Argon2id hash for unknown users, made once with the injected hasher (same parameters and gate).</summary>
    private string DummyHash()
    {
        lock (DummyGate)
        {
            return dummyHash ??= hasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
        }
    }

    private static async Task<AuthResult> FailAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string login, string outcome, ClientInfo client, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await IdentityDb.LogAttemptAsync(connection, tx, login, outcome, client, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AuthResult.Failed;
    }
}

/// <summary>Failed passwords and codes, counted towards the automatic lock (FR-KRN-IAM-01; ruling P3).</summary>
internal static class Lockouts
{
    /// <summary>
    /// Adds one failure atomically (review finding 2); at the threshold the account locks until the lock time. The lock
    /// event is raised once, by the request that reaches the threshold.
    /// </summary>
    public static async Task CountFailureAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, IdentityPolicy policy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var failed = await IdentityDb.IncrementFailuresAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (Lockout.AfterFailure(failed, now, policy.Password) is { } until)
        {
            await IdentityDb.SetLockedUntilAsync(connection, tx, userId, until, cancellationToken).ConfigureAwait(false);
            await IdentityDb.SetStatusAsync(connection, tx, userId, UserStatuses.Locked, userId, now, cancellationToken).ConfigureAwait(false);
            if (failed == policy.Password.LockoutThreshold)
            {
                await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.UserLocked, userId, userId, now, new { automatic = true, locked_until = until }, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Refresh tokens: <c>{session id}.{256 random bits}</c>, so a reused old token can be traced to its session.</summary>
internal static class SessionTokens
{
    public static string New(Guid sessionId) => sessionId.ToString("N") + "." + OpaqueTokens.New();

    public static bool TryParse(string? token, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        return token is { Length: > 33 and < 200 } && token[32] == '.' && Guid.TryParseExact(token[..32], "N", out sessionId);
    }
}

/// <summary>New passwords: policy rules plus the history check against stored hashes (FR-ADM-USR-20).</summary>
internal static class Passwords
{
    public static async Task<IReadOnlyList<string>> ValidateNewAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, string? password, PasswordPolicy policy, IPasswordHasher hasher, CancellationToken cancellationToken)
    {
        var errors = PasswordRules.Check(password, policy);
        if (errors.Count > 0)
        {
            return errors;
        }

        foreach (var old in await IdentityDb.RecentPasswordHashesAsync(connection, tx, userId, policy.HistoryCount, cancellationToken).ConfigureAwait(false))
        {
            if (hasher.Verify(password!, old, hasher.Algorithm, out _))
            {
                return [PasswordRules.Reused];
            }
        }

        return [];
    }
}

/// <summary>Authenticator-app enrolment shared by self-service and the required enrolment at sign-in (FR-KRN-IAM-02).</summary>
internal static class MfaEnrolments
{
    public const string CodeInvalid = "errors.mfa.code_invalid";
    public const string EmailCodeInvalid = "errors.mfa.email_code_invalid";

    /// <summary>A pending e-mail factor (slice S1.11b2, CR-009), labelled with the masked address; its first code is e-mailed by the caller.</summary>
    public static async Task<MfaEnrolment> StartEmailAsync(NpgsqlConnection connection, NpgsqlTransaction tx, UserAccount account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await IdentityDb.HasActiveEmailFactorAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new MfaRequestRefusedException(MfaRequestRefusedException.MethodNotAllowed);
        }

        await IdentityDb.ExecuteAsync(connection, tx, "delete from iam.mfa_devices where user_id = $1 and status = 'pending'", cancellationToken, account.Id).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(connection, tx, """
            insert into iam.mfa_devices (id, user_id, kind, secret, label, last_used_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'email', null, $3, null, 'pending', $4, $2, $4, $2)
            """, cancellationToken, id, account.Id, IdentityMail.Masked(account.Email), now).ConfigureAwait(false);
        return new MfaEnrolment(id, null, null, MfaKinds.Email);
    }

    public static async Task<MfaEnrolment> StartAsync(NpgsqlConnection connection, NpgsqlTransaction tx, UserAccount account, string? label, string tenantCode, IFieldEncryptor encryptor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // An unfinished earlier enrolment is replaced, so pending secrets do not pile up.
        await IdentityDb.ExecuteAsync(connection, tx, "delete from iam.mfa_devices where user_id = $1 and status = 'pending'", cancellationToken, account.Id).ConfigureAwait(false);
        var secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(connection, tx, """
            insert into iam.mfa_devices (id, user_id, kind, secret, label, last_used_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'totp', $3, $4, null, 'pending', $5, $2, $5, $2)
            """, cancellationToken, id, account.Id, encryptor.Encrypt(secret, IdentityDb.MfaSecretPurpose), label is { Length: > 100 } ? label[..100] : label, now).ConfigureAwait(false);
        return new MfaEnrolment(id, Totp.EnrolmentUri("ERP " + tenantCode, account.Username, secret), Base32.Encode(secret));
    }

    /// <summary>Activates a pending device with its first code; recovery codes for the first device, empty for another, null if the code is wrong.</summary>
    public static async Task<IReadOnlyList<string>?> ConfirmAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, Guid deviceId, string? code, IdentityPolicy policy, IFieldEncryptor encryptor, IPasswordHasher hasher, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);

        // The e-mail factor (slice S1.11b2): confirmed by the code e-mailed for this device.
        var kind = await IdentityDb.ScalarAsync<string?>(connection, tx, "select kind from iam.mfa_devices where id = $1 and user_id = $2 and status = 'pending'", cancellationToken, deviceId, userId).ConfigureAwait(false);
        if (kind == MfaKinds.Email)
        {
            var firstFactor = !await IdentityDb.HasActiveMfaAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
            if (!policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal)
                || !await EmailCodes.VerifyAsync(connection, tx, encryptor, userId, EmailCodes.SignIn, deviceId, code, policy.Email.CodeAttempts, userId, now, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            await IdentityDb.ExecuteAsync(connection, tx, """
                update iam.mfa_devices set status = 'active', last_used_at = $3, updated_at = $3, updated_by = $2, row_version = row_version + 1 where id = $1 and user_id = $2
                """, cancellationToken, deviceId, userId, now).ConfigureAwait(false);
            await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.MfaEnrolled, userId, userId, now, new { device = deviceId, kind = MfaKinds.Email }, cancellationToken).ConfigureAwait(false);
            return firstFactor ? await IdentityDb.NewRecoveryCodesAsync(connection, tx, userId, policy.Mfa.RecoveryCodeCount, hasher, userId, now, cancellationToken).ConfigureAwait(false) : [];
        }

        var device = (await IdentityDb.MfaDevicesAsync(connection, tx, userId, "pending", cancellationToken).ConfigureAwait(false)).Find(d => d.Id == deviceId);
        if (device?.Secret is null)
        {
            return null;
        }

        var step = Totp.Verify(encryptor.Decrypt(device.Secret, IdentityDb.MfaSecretPurpose), code, now, null);
        var first = !await IdentityDb.HasActiveMfaAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        if (step is not { } accepted || !await IdentityDb.MarkMfaUsedAsync(connection, tx, device.Id, accepted, userId, now, "active", cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await IdentityDb.RaiseAsync(connection, tx, IdentityEvents.MfaEnrolled, userId, userId, now, new { device = device.Id, kind = "totp" }, cancellationToken).ConfigureAwait(false);
        return first ? await IdentityDb.NewRecoveryCodesAsync(connection, tx, userId, policy.Mfa.RecoveryCodeCount, hasher, userId, now, cancellationToken).ConfigureAwait(false) : [];
    }
}
