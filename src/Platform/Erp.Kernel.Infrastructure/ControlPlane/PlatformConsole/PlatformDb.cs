using System.Net;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;



/// <summary>
/// The platform's own field key (slice S1.17a, CR-073 Q2): encrypts the authenticator secrets of vendor staff. It lives in
/// the secret store, never in a table, and is created by the migrator's <c>migrate</c> (like the customer keys, S1.05 P7).
/// </summary>
public static class PlatformFieldKey
{
    public const string Reference = "platform/field-key-v1";
    public const byte KeyVersion = 1;
    public const string MfaSecretPurpose = "cp.platform_mfa_devices.secret";

    public static async Task EnsureAsync(ISecretStore secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (await secrets.GetAsync(Reference, cancellationToken).ConfigureAwait(false) is null)
        {
            await secrets.PutAsync(Reference, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The encryptor, or null when <c>migrate</c> has not created the key yet (the console then signs nobody in).</summary>
    public static async Task<IFieldEncryptor?> LoadAsync(ISecretStore secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var stored = await secrets.GetAsync(Reference, cancellationToken).ConfigureAwait(false);
        return stored is null ? null : new AesGcmFieldEncryptor(Convert.FromBase64String(stored), KeyVersion);
    }
}

/// <summary>Parameterized SQL over the control plane for the platform console. No string-built values.</summary>
internal static class PlatformDb
{
    public static IPAddress? Address(PlatformRequestInfo request) => request.IpAddress is not null && IPAddress.TryParse(request.IpAddress, out var ip) ? ip : null;

    public static async Task<NpgsqlConnection> OpenAsync(ControlPlaneOptions options, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    public static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params object?[] values)
    {
#pragma warning disable CA2100 // constant SQL text; every value is a parameter
        var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(value switch
            {
                null => new NpgsqlParameter { Value = DBNull.Value },
                IPAddress ip => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Inet, Value = ip },
                Json json => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = json.Text },
                _ => new NpgsqlParameter { Value = value },
            });
        }

        return command;
    }

    public static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? default : (T)result;
    }

    public static async Task<List<T>> ReadAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(map(reader));
        }

        return list;
    }

    internal sealed record Json(string Text)
    {
        public static Json Of(object value) => new(JsonSerializer.Serialize(value));
    }

    // ------------------------------------------------------------------ accounts

    internal sealed record Account(Guid Id, string Email, string DisplayName, string Role, string Status, bool MfaEnrolled,
        string? PasswordHash, string? HashAlgorithm, int FailedAttempts, DateTimeOffset? LockedUntil);

    private const string AccountSelect = """
        select u.id, u.email, u.display_name, u.role, u.status, u.mfa_enrolled, c.password_hash, c.hash_algorithm, coalesce(c.failed_attempts, 0), c.locked_until
        from cp.platform_users u left join cp.platform_credentials c on c.platform_user_id = u.id
        """;

    private static Account MapAccount(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5),
        r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9));

    /// <summary>
    /// The account with that e-mail (not deleted), its user row locked so counters and sessions change in one order. The lock is taken
    /// first and the account read by a second statement (S1.17a review finding 1): in READ COMMITTED a statement that waited for the
    /// lock would still return the credential row (failures, lock end) as it was before the request it waited for, so parallel guesses
    /// would all pass the lock check. The second statement sees what the earlier request committed.
    /// </summary>
    public static async Task<Account?> FindByEmailForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, string email, CancellationToken ct) =>
        await ScalarAsync<Guid?>(c, tx, "select id from cp.platform_users where email = $1 and not is_deleted for update", ct, email.Trim().ToLowerInvariant()).ConfigureAwait(false) is { } id
            ? await ReadAccountAsync(c, tx, id, ct).ConfigureAwait(false)
            : null;

    public static async Task<Account?> GetForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        await ScalarAsync<Guid?>(c, tx, "select id from cp.platform_users where id = $1 and not is_deleted for update", ct, id).ConfigureAwait(false) is { } locked
            ? await ReadAccountAsync(c, tx, locked, ct).ConfigureAwait(false)
            : null;

    /// <summary>Reads the account after its row lock is held (a new statement, so it sees every change committed before the lock).</summary>
    private static async Task<Account?> ReadAccountAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        (await ReadAsync(c, tx, AccountSelect + " where u.id = $1", MapAccount, ct, id).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>
    /// Adds one failure; at the threshold the credential locks until the lock time (ruling Q4: 5 failures, 15 minutes). True when this
    /// failure set a lock (the caller audits every new lock). Callers hold the user row and refuse a locked account before counting, and
    /// reset the count once a lock has ended, so a failure never lands on a locked credential.
    /// </summary>
    public static async Task<bool> CountFailureAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var failed = await ScalarAsync<int>(c, tx, "update cp.platform_credentials set failed_attempts = failed_attempts + 1 where platform_user_id = $1 returning failed_attempts", ct, userId).ConfigureAwait(false);
        if (Domain.Identity.Lockout.AfterFailure(failed, now, Domain.ControlPlane.PlatformSignInPolicy.Password) is { } until)
        {
            await ExecuteAsync(c, tx, "update cp.platform_credentials set locked_until = $2 where platform_user_id = $1", ct, userId, until).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public static Task ResetFailuresAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, CancellationToken ct) =>
        ExecuteAsync(c, tx, "update cp.platform_credentials set failed_attempts = 0, locked_until = null where platform_user_id = $1 and (failed_attempts <> 0 or locked_until is not null)", ct, userId);

    // ------------------------------------------------------------------ one-time tokens

    internal sealed record OneTimeToken(Guid Id, Guid UserId);

    public static async Task<string> IssueTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string purpose, TimeSpan lifetime, Guid actor, DateTimeOffset now, CancellationToken ct)
    {
        // Retention (S1.17a review finding 9): the person's used or expired tokens older than a day go when a new one is issued, so the
        // table stays a handful of rows per person. They hold only hashes; the audit keeps the record of every step.
        await ExecuteAsync(c, tx, "delete from cp.platform_tokens where platform_user_id = $1 and coalesce(used_at, expires_at) < $2",
            ct, userId, now.AddDays(-1)).ConfigureAwait(false);
        var token = OpaqueTokens.New();
        await ExecuteAsync(c, tx, """
            insert into cp.platform_tokens (id, platform_user_id, purpose, token_hash, expires_at, used_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, null, $6, $7, $6, $7)
            """, ct, Guid.CreateVersion7(now), userId, purpose, OpaqueTokens.Hash(token), now + lifetime, now, actor).ConfigureAwait(false);
        return token;
    }

    /// <summary>The owner of a valid token, read without a lock (so the caller can lock the user first, then the token).</summary>
    public static Task<Guid?> TokenOwnerAsync(NpgsqlConnection c, NpgsqlTransaction tx, string? token, string purpose, DateTimeOffset now, CancellationToken ct) =>
        string.IsNullOrEmpty(token) || token.Length > 200
            ? Task.FromResult<Guid?>(null)
            : ScalarAsync<Guid?>(c, tx, "select platform_user_id from cp.platform_tokens where token_hash = $1 and purpose = $2 and used_at is null and expires_at > $3", ct, OpaqueTokens.Hash(token), purpose, now);

    public static async Task<OneTimeToken?> FindTokenForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, string? token, string purpose, DateTimeOffset now, CancellationToken ct) =>
        string.IsNullOrEmpty(token) || token.Length > 200
            ? null
            : (await ReadAsync(c, tx, "select id, platform_user_id from cp.platform_tokens where token_hash = $1 and purpose = $2 and used_at is null and expires_at > $3 for update",
                r => new OneTimeToken(r.GetGuid(0), r.GetGuid(1)), ct, OpaqueTokens.Hash(token), purpose, now).ConfigureAwait(false)).FirstOrDefault();

    public static Task UseTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tokenId, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(c, tx, "update cp.platform_tokens set used_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1", ct, tokenId, now, actor);

    /// <summary>Ends every still-valid token of the user (all purposes when <paramref name="purpose"/> is null).</summary>
    public static Task ExpireTokensAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string? purpose, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(c, tx, """
            update cp.platform_tokens set expires_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1
            where platform_user_id = $1 and ($2::text is null or purpose = $2) and used_at is null and expires_at > $3
            """, ct, userId, purpose, now, actor);

    // ------------------------------------------------------------------ authenticators

    internal sealed record Device(Guid Id, byte[] Secret, DateTimeOffset? LastUsedAt);

    public static Task<List<Device>> DevicesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string status, CancellationToken ct) =>
        ReadAsync(c, tx, "select id, secret, last_used_at from cp.platform_mfa_devices where platform_user_id = $1 and status = $2 and secret is not null order by created_at for update",
            r => new Device(r.GetGuid(0), r.GetFieldValue<byte[]>(1), r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2)), ct, userId, status);

    /// <summary>Records the step a code was used for; false when that step (or a later one) was already used (replay).</summary>
    public static async Task<bool> MarkDeviceUsedAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, long step, Guid actor, DateTimeOffset now, string? newStatus, CancellationToken ct) =>
        await ExecuteAsync(c, tx, """
            update cp.platform_mfa_devices set last_used_at = $2, status = coalesce($5, status), updated_at = $3, updated_by = $4, row_version = row_version + 1
            where id = $1 and (last_used_at is null or last_used_at < $2)
            """, ct, deviceId, Domain.Identity.Totp.StartOfStep(step), now, actor, newStatus).ConfigureAwait(false) == 1;

    /// <summary>The step of the first active authenticator that accepts the code (replay refused), or null.</summary>
    public static async Task<bool> VerifyCodeAsync(NpgsqlConnection c, NpgsqlTransaction tx, IFieldEncryptor encryptor, Guid userId, string? code, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var device in await DevicesAsync(c, tx, userId, "active", ct).ConfigureAwait(false))
        {
            var secret = encryptor.Decrypt(device.Secret, PlatformFieldKey.MfaSecretPurpose);
            var step = Domain.Identity.Totp.Verify(secret, code, now, device.LastUsedAt is { } used ? Domain.Identity.Totp.StepAt(used) : null);
            if (step is { } accepted && await MarkDeviceUsedAsync(c, tx, device.Id, accepted, userId, now, null, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<bool> HasActiveDeviceAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, CancellationToken ct) =>
        await ScalarAsync<bool>(c, tx, "select exists (select 1 from cp.platform_mfa_devices where platform_user_id = $1 and status = 'active')", ct, userId).ConfigureAwait(false);

    // ------------------------------------------------------------------ sessions

    internal sealed record Session(Guid Id, Guid UserId, DateTimeOffset LastSeenAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? RefreshHash, string? PreviousRefreshHash);

    public static async Task<Session?> SessionForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId, CancellationToken ct) =>
        (await ReadAsync(c, tx, "select id, platform_user_id, last_seen_at, expires_at, revoked_at, refresh_token_hash, previous_refresh_hash from cp.platform_sessions where id = $1 for update",
            r => new Session(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2), r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)), ct, sessionId).ConfigureAwait(false)).FirstOrDefault();

    public static Task<Guid?> SessionOwnerAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId, CancellationToken ct) =>
        ScalarAsync<Guid?>(c, tx, "select platform_user_id from cp.platform_sessions where id = $1", ct, sessionId);

    public static Task InsertSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, Guid userId, DateTimeOffset now, PlatformRequestInfo request, string refreshHash, CancellationToken ct) =>
        ExecuteAsync(c, tx, """
            insert into cp.platform_sessions (id, platform_user_id, issued_at, last_seen_at, expires_at, ip_address, user_agent, revoked_at, revoked_reason, refresh_token_hash, previous_refresh_hash, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, null, null, $7, null, $3, $2)
            """, ct, id, userId, now, now.AddMinutes(Domain.ControlPlane.PlatformSignInPolicy.AbsoluteMinutes), Address(request),
            request.UserAgent is { Length: > 300 } ua ? ua[..300] : request.UserAgent, refreshHash);

    public static Task<int> RevokeSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId, string reason, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(c, tx, "update cp.platform_sessions set revoked_at = $2, revoked_reason = $3 where id = $1 and revoked_at is null", ct, sessionId, now, reason);

    public static Task<int> RevokeAllSessionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string reason, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(c, tx, "update cp.platform_sessions set revoked_at = $2, revoked_reason = $3 where platform_user_id = $1 and revoked_at is null", ct, userId, now, reason);
}
