using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;


/// <summary>
/// Platform access tokens (slice S1.17a, ruling Q1): ES256, 5 minutes, signed with the console's own key (its own key id,
/// never a customer key) for the console's own audience. Claims: <c>sub</c> (platform user), <c>sid</c> (platform session),
/// <c>platform</c> = <c>1</c>. A customer token is never accepted by a platform endpoint, nor this token by a customer one.
/// </summary>
public sealed class PlatformTokenIssuer(TokenSigningKeys keys, string issuer, string audience)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public const string PlatformClaim = PlatformClaims.Platform;

    public string Audience => audience;

    public (string Token, DateTimeOffset ExpiresAt) Issue(Guid userId, Guid sessionId, DateTimeOffset now)
    {
        var expires = now + Lifetime;
        var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([new Claim("sub", userId.ToString()), new Claim("sid", sessionId.ToString()), new Claim(PlatformClaim, "1")]),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.EcdsaSha256),
        });
        return (token, expires);
    }
}

/// <summary>
/// Sign-in of vendor staff on the platform host names (FR-ADM-PLT-10; slice S1.17 Build item 2, rulings Q1, Q2, Q4).
/// Password, then a current authenticator code, always; no e-mail code, no remembered browser. Every failure before the
/// password is proven answers the same after the same Argon2id work (unknown e-mail, wrong password, disabled, locked).
/// Five failures (password or code) lock the account for 15 minutes. Sessions end after 15 minutes without a request and
/// 8 hours after sign-in; every request checks the session again (<see cref="CheckSessionAsync"/>), so a disabled person
/// or an ended session is refused at once. Every sign-in, failure and activation is in cp.platform_audit.
/// </summary>
public sealed class PlatformSignIn(ControlPlaneOptions options, IClock clock, IPasswordHasher hasher, PlatformTokenIssuer issuer, IFieldEncryptor? encryptor) : IPlatformSignIn
{
    public const string ActivationPurpose = "activation";
    public const string ChallengePurpose = "mfa_challenge";
    private const int MaxLoginLength = 320;
    private const int MaxPasswordLength = 1024;

    private static readonly Lock DummyGate = new();
    private static string? dummyHash;

    public async Task<PlatformAuthResult> SignInAsync(string? email, string? password, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password) || email.Length > MaxLoginLength || password.Length > MaxPasswordLength || encryptor is null)
        {
            return await FailAsync(connection, tx, null, email, "sign_in", "malformed", request, now, cancellationToken).ConfigureAwait(false);
        }

        var account = await PlatformDb.FindByEmailForUpdateAsync(connection, tx, email, cancellationToken).ConfigureAwait(false);
        if (account?.PasswordHash is null)
        {
            hasher.Verify(password, DummyHash(), hasher.Algorithm, out _);
            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_credentials set failed_attempts = failed_attempts where false", cancellationToken).ConfigureAwait(false);
            return await FailAsync(connection, tx, account?.Id, email, "sign_in", account is null ? "unknown" : "not_activated", request, now, cancellationToken).ConfigureAwait(false);
        }

        var ok = hasher.Verify(password, account.PasswordHash, account.HashAlgorithm!, out var needsRehash);
        if (account.Status != "active")
        {
            return await FailAsync(connection, tx, account.Id, email, "sign_in", "disabled", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (account.LockedUntil is { } until && until > now)
        {
            return await FailAsync(connection, tx, account.Id, email, "sign_in", "locked", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (account.LockedUntil is not null)
        {
            await PlatformDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false); // the lock has ended: a fresh count
        }

        if (!ok)
        {
            return await CountAndFailAsync(connection, tx, account.Id, email, "sign_in", "bad_password", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (!await PlatformDb.HasActiveDeviceAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false))
        {
            // An authenticator is always required (ruling Q4); without one the person needs a new activation link.
            return await FailAsync(connection, tx, account.Id, email, "sign_in", "no_authenticator", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (needsRehash)
        {
            await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_credentials set password_hash = $2, hash_algorithm = $3 where platform_user_id = $1",
                cancellationToken, account.Id, hasher.Hash(password), hasher.Algorithm).ConfigureAwait(false);
        }

        // The failure count is not reset here: only a session resets it, so a known password cannot wipe failed codes.
        var challenge = await PlatformDb.IssueTokenAsync(connection, tx, account.Id, ChallengePurpose, TimeSpan.FromMinutes(PlatformSignInPolicy.ChallengeMinutes), account.Id, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAuthResult(PlatformAuthOutcome.MfaRequired, ChallengeToken: challenge);
    }

    public async Task<PlatformAuthResult> CompleteMfaAsync(string? challengeToken, string? code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var owner = await PlatformDb.TokenOwnerAsync(connection, tx, challengeToken, ChallengePurpose, now, cancellationToken).ConfigureAwait(false);
        var account = owner is { } id ? await PlatformDb.GetForUpdateAsync(connection, tx, id, cancellationToken).ConfigureAwait(false) : null;
        var token = account is null ? null : await PlatformDb.FindTokenForUpdateAsync(connection, tx, challengeToken, ChallengePurpose, now, cancellationToken).ConfigureAwait(false);
        if (account is null || token is null || encryptor is null)
        {
            return await FailAsync(connection, tx, account?.Id, account?.Email, "sign_in.mfa", "challenge_invalid", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (account.Status != "active" || account.PasswordHash is null || (account.LockedUntil is { } until && until > now))
        {
            return await FailAsync(connection, tx, account.Id, account.Email, "sign_in.mfa", account.Status != "active" ? "disabled" : "locked", request, now, cancellationToken).ConfigureAwait(false);
        }

        if (account.LockedUntil is not null)
        {
            await PlatformDb.ResetFailuresAsync(connection, tx, account.Id, cancellationToken).ConfigureAwait(false); // a lock that ended: a fresh count
        }

        if (!await PlatformDb.VerifyCodeAsync(connection, tx, encryptor, account.Id, code, now, cancellationToken).ConfigureAwait(false))
        {
            return await CountAndFailAsync(connection, tx, account.Id, account.Email, "sign_in.mfa", "bad_code", request, now, cancellationToken).ConfigureAwait(false);
        }

        await PlatformDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        var tokens = await StartSessionAsync(connection, tx, account.Id, request, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.sign_in", null, new { session = tokens.SessionId }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAuthResult(PlatformAuthOutcome.Tokens, tokens);
    }

    /// <summary>
    /// First step of an activation link (an invited person, or one whose sign-in an admin reset): a new authenticator secret
    /// to set up. Nothing is in force until <see cref="CompleteActivationAsync"/>; a second start replaces the pending device.
    /// </summary>
    public async Task<PlatformEnrolment?> StartActivationAsync(string? activationToken, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var owner = await PlatformDb.TokenOwnerAsync(connection, tx, activationToken, ActivationPurpose, now, cancellationToken).ConfigureAwait(false);
        var account = owner is { } id ? await PlatformDb.GetForUpdateAsync(connection, tx, id, cancellationToken).ConfigureAwait(false) : null;
        if (account is not { Status: "active" } || encryptor is null
            || await PlatformDb.FindTokenForUpdateAsync(connection, tx, activationToken, ActivationPurpose, now, cancellationToken).ConfigureAwait(false) is null)
        {
            return null;
        }

        await PlatformDb.ExecuteAsync(connection, tx, "delete from cp.platform_mfa_devices where platform_user_id = $1 and status = 'pending'", cancellationToken, account.Id).ConfigureAwait(false);
        var secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        var deviceId = Guid.CreateVersion7(now);
        await PlatformDb.ExecuteAsync(connection, tx, """
            insert into cp.platform_mfa_devices (id, platform_user_id, kind, secret, label, last_used_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'totp', $3, null, null, 'pending', $4, $2, $4, $2)
            """, cancellationToken, deviceId, account.Id, encryptor.Encrypt(secret, PlatformFieldKey.MfaSecretPurpose), now).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformEnrolment(deviceId, account.Email, account.DisplayName, Base32.Encode(secret), Totp.EnrolmentUri("ERP platform", account.Email, secret));
    }

    /// <summary>
    /// Second step of an activation link: the new password and the first code of the authenticator set up in the first step.
    /// Password, authenticator and link use are written together with the first session, or nothing is.
    /// </summary>
    public async Task<PlatformAuthResult> CompleteActivationAsync(string? activationToken, string? newPassword, Guid deviceId, string? code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var owner = await PlatformDb.TokenOwnerAsync(connection, tx, activationToken, ActivationPurpose, now, cancellationToken).ConfigureAwait(false);
        var account = owner is { } id ? await PlatformDb.GetForUpdateAsync(connection, tx, id, cancellationToken).ConfigureAwait(false) : null;
        var token = account is { Status: "active" } ? await PlatformDb.FindTokenForUpdateAsync(connection, tx, activationToken, ActivationPurpose, now, cancellationToken).ConfigureAwait(false) : null;
        if (account is null || token is null || encryptor is null || newPassword is { Length: > MaxPasswordLength })
        {
            return await FailAsync(connection, tx, account?.Id, account?.Email, "activation", "link_invalid", request, now, cancellationToken).ConfigureAwait(false);
        }

        var errors = PasswordRules.Check(newPassword, PlatformSignInPolicy.Password);
        if (errors.Count > 0)
        {
            return await RefuseActivationAsync(connection, tx, account.Id, "password_rules", request, new PlatformAuthResult(PlatformAuthOutcome.Invalid, Errors: errors), cancellationToken).ConfigureAwait(false);
        }

        var device = (await PlatformDb.DevicesAsync(connection, tx, account.Id, "pending", cancellationToken).ConfigureAwait(false)).Find(d => d.Id == deviceId);
        var step = device is null ? null : Totp.Verify(encryptor.Decrypt(device.Secret, PlatformFieldKey.MfaSecretPurpose), code, now, null);
        if (device is null || step is not { } accepted)
        {
            return await RefuseActivationAsync(connection, tx, account.Id, "bad_code", request, new PlatformAuthResult(PlatformAuthOutcome.Invalid, Errors: [PlatformErrors.CodeInvalid]), cancellationToken).ConfigureAwait(false);
        }

        // A reset person's earlier authenticators were revoked by the reset; activation leaves exactly this one active.
        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_mfa_devices set status = 'revoked', updated_at = $2, updated_by = $1, row_version = row_version + 1 where platform_user_id = $1 and status = 'active'",
            cancellationToken, account.Id, now).ConfigureAwait(false);
        await PlatformDb.MarkDeviceUsedAsync(connection, tx, device.Id, accepted, account.Id, now, "active", cancellationToken).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(connection, tx, """
            insert into cp.platform_credentials (platform_user_id, password_hash, hash_algorithm, password_changed_at, failed_attempts, locked_until)
            values ($1, $2, $3, $4, 0, null)
            on conflict (platform_user_id) do update set password_hash = excluded.password_hash, hash_algorithm = excluded.hash_algorithm,
                password_changed_at = excluded.password_changed_at, failed_attempts = 0, locked_until = null
            """, cancellationToken, account.Id, hasher.Hash(newPassword!), hasher.Algorithm, now).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_users set mfa_enrolled = true, updated_at = $2, updated_by = $1, row_version = row_version + 1 where id = $1",
            cancellationToken, account.Id, now).ConfigureAwait(false);
        await PlatformDb.UseTokenAsync(connection, tx, token.Id, account.Id, now, cancellationToken).ConfigureAwait(false);
        await PlatformDb.ExpireTokensAsync(connection, tx, account.Id, null, account.Id, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.activation", null, new { device = device.Id }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var tokens = await StartSessionAsync(connection, tx, account.Id, request, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, account.Id, "platform.sign_in", null, new { session = tokens.SessionId, activation = true }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAuthResult(PlatformAuthOutcome.Tokens, tokens);
    }

    /// <summary>
    /// A new access token for a live session, with a rotated refresh token. A refresh is not activity: it does not move the
    /// idle clock, so an open but unused console still ends after 15 minutes. A replaced refresh token that comes back ends the session.
    /// </summary>
    public async Task<PlatformAuthResult> RefreshAsync(string? refreshToken, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryParseRefresh(refreshToken, out var sessionId))
        {
            return PlatformAuthResult.Failed;
        }

        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await PlatformDb.SessionOwnerAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false) is not { } owner)
        {
            return PlatformAuthResult.Failed;
        }

        var account = await PlatformDb.GetForUpdateAsync(connection, tx, owner, cancellationToken).ConfigureAwait(false); // lock order: user, then session
        var session = await PlatformDb.SessionForUpdateAsync(connection, tx, sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.RevokedAt is not null)
        {
            return PlatformAuthResult.Failed;
        }

        var presented = OpaqueTokens.Hash(refreshToken!);
        if (!Matches(session.RefreshHash, presented))
        {
            if (!Matches(session.PreviousRefreshHash, presented))
            {
                return PlatformAuthResult.Failed;
            }

            return await EndAsync(connection, tx, session, "refresh_reuse", request, now, cancellationToken).ConfigureAwait(false);
        }

        var ended = PlatformSignInPolicy.EndReason(now, session.LastSeenAt, session.ExpiresAt, session.RevokedAt)
            ?? (account is not { Status: "active", MfaEnrolled: true } ? "user_" + (account?.Status ?? "missing") : null);
        if (ended is not null)
        {
            return await EndAsync(connection, tx, session, ended, request, now, cancellationToken).ConfigureAwait(false);
        }

        var refresh = NewRefresh(session.Id);
        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_sessions set previous_refresh_hash = refresh_token_hash, refresh_token_hash = $2 where id = $1",
            cancellationToken, session.Id, OpaqueTokens.Hash(refresh)).ConfigureAwait(false);
        var (access, expires) = issuer.Issue(session.UserId, session.Id, now);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformAuthResult(PlatformAuthOutcome.Tokens, new PlatformTokenPair(access, expires, refresh, session.Id));
    }

    public async Task SignOutAsync(Guid userId, Guid sessionId, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_sessions set revoked_at = $3, revoked_reason = 'sign_out' where id = $1 and platform_user_id = $2 and revoked_at is null",
                cancellationToken, sessionId, userId, now).ConfigureAwait(false) == 1)
        {
            await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform.sign_out", null, new { session = sessionId }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The check of every authenticated console request: the session is live (not revoked, not past 8 hours, not idle 15
    /// minutes) and its person is active with an authenticator. A live session's last use moves to now; an ended one is
    /// revoked with its reason and audited. Null means "sign in again".
    /// </summary>
    public async Task<PlatformCaller?> CheckSessionAsync(Guid userId, Guid sessionId, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(connection, tx, """
            select s.last_seen_at, s.expires_at, s.revoked_at, u.email, u.display_name, u.role, u.status, u.mfa_enrolled, u.is_deleted
            from cp.platform_sessions s join cp.platform_users u on u.id = s.platform_user_id
            where s.id = $1 and s.platform_user_id = $2
            """, r => (LastSeen: r.GetFieldValue<DateTimeOffset>(0), Expires: r.GetFieldValue<DateTimeOffset>(1), Revoked: r.IsDBNull(2) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(2),
                Email: r.GetString(3), Name: r.GetString(4), Role: r.GetString(5), Status: r.GetString(6), Enrolled: r.GetBoolean(7), Deleted: r.GetBoolean(8)),
            cancellationToken, sessionId, userId).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var s = rows[0];
        if (s.Revoked is not null)
        {
            return null;
        }

        var ended = PlatformSignInPolicy.EndReason(now, s.LastSeen, s.Expires, null) ?? (s.Status != "active" || s.Deleted || !s.Enrolled ? "user_" + s.Status : null);
        if (ended is not null)
        {
            if (await PlatformDb.RevokeSessionAsync(connection, tx, sessionId, ended, now, cancellationToken).ConfigureAwait(false) == 1)
            {
                await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform.session_ended", null, new { session = sessionId, reason = ended }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        await PlatformDb.ExecuteAsync(connection, tx, "update cp.platform_sessions set last_seen_at = $2 where id = $1 and last_seen_at < $2", cancellationToken, sessionId, now).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformCaller(userId, sessionId, s.Email, s.Name, s.Role);
    }

    private async Task<PlatformTokenPair> StartSessionAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, PlatformRequestInfo request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await PlatformDb.ResetFailuresAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false);
        var sessionId = Guid.CreateVersion7(now);
        var refresh = NewRefresh(sessionId);
        await PlatformDb.InsertSessionAsync(connection, tx, sessionId, userId, now, request, OpaqueTokens.Hash(refresh), cancellationToken).ConfigureAwait(false);
        var (access, expires) = issuer.Issue(userId, sessionId, now);
        return new PlatformTokenPair(access, expires, refresh, sessionId);
    }

    private async Task<PlatformAuthResult> EndAsync(NpgsqlConnection connection, NpgsqlTransaction tx, PlatformDb.Session session, string reason, PlatformRequestInfo request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await PlatformDb.RevokeSessionAsync(connection, tx, session.Id, reason, now, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, tx, clock, session.UserId, "platform.session_ended", null, new { session = session.Id, reason }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return PlatformAuthResult.Failed;
    }

    /// <summary>An activation step refused (password rules or a wrong first code): nothing changes but the audit row (review finding 7).</summary>
    private async Task<PlatformAuthResult> RefuseActivationAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, string reason, PlatformRequestInfo request, PlatformAuthResult result, CancellationToken cancellationToken)
    {
        await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform.activation", null, new { reason }, PlatformAudit.Failed, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<PlatformAuthResult> CountAndFailAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, string email, string action, string reason, PlatformRequestInfo request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await PlatformDb.CountFailureAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false))
        {
            await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform.locked", null, new { minutes = PlatformSignInPolicy.Password.LockoutMinutes }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        }

        return await FailAsync(connection, tx, userId, email, action, reason, request, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlatformAuthResult> FailAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid? userId, string? email, string action, string reason, PlatformRequestInfo request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _ = now;
        var typed = email is { Length: > 320 } ? email[..320] : email;
        await PlatformAudit.WriteAsync(connection, tx, clock, userId, "platform." + action, null, new { email = typed, reason }, PlatformAudit.Failed, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return PlatformAuthResult.Failed;
    }

    private static string NewRefresh(Guid sessionId) => sessionId.ToString("N") + "." + OpaqueTokens.New();

    private static bool TryParseRefresh(string? token, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        return token is { Length: > 33 and < 200 } && token[32] == '.' && Guid.TryParseExact(token[..32], "N", out sessionId);
    }

    private static bool Matches(string? storedHash, string presentedHash) =>
        storedHash is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(storedHash), Encoding.ASCII.GetBytes(presentedHash));

    private string DummyHash()
    {
        lock (DummyGate)
        {
            return dummyHash ??= hasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
        }
    }
}

