using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>The SQL of push tokens (slice S1.61b Build item 11): the token is sealed per phone and provider and read back only by the sender.</summary>
internal static class PushTokenRows
{
    public const string DeviceRevoked = "device_revoked";
    public const string DeviceBlocked = "device_blocked";
    public const string SignedOut = "signed_out";

    public static string Purpose(Guid deviceId, string provider) => $"ntf.push_tokens.token:{deviceId:D}:{provider}";

    /// <summary>Security event of a token registered on a phone (review S1.61b M3): phone, provider and person, never the token or its hash.</summary>
    public const string RegisteredEvent = "ntf.push_token.registered";

    /// <summary>Security event of a token ended (moved to another phone, sign-out, revoke, block, the provider's answer), with the reason.</summary>
    public const string EndedEvent = "ntf.push_token.ended";

    /// <summary>Ends every active token of a phone (revoke, block, sign-out: FR-HRM-NTF-15), each with its security event. Runs in the caller's transaction.</summary>
    public static Task<int> EndForDeviceAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid deviceId, string reason, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        EndAsync(c, tx, "device_id = $1 and status = 'active'", "revoked", reason, actor, now, ct, deviceId);

    /// <summary>Ends the tokens of the phone a session was bound to (sign-out of a phone).</summary>
    public static Task<int> EndForSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId, string reason, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        EndAsync(c, tx, "device_id = (select device_id from iam.sessions where id = $1) and status = 'active'", "revoked", reason, actor, now, ct, sessionId);

    /// <summary>Ends the active tokens the condition (over <c>$1</c>…) names, with status and reason, and raises one security event per token ended.</summary>
    public static async Task<int> EndAsync(NpgsqlConnection c, NpgsqlTransaction tx, string where, string status, string reason, Guid actor, DateTimeOffset now, CancellationToken ct,
        params object?[] values)
    {
        var n = values.Length;
        var ended = await NotificationConsumer.ReadAsync(c, tx, $"""
            update ntf.push_tokens set status = ${n + 1}, ended_at = ${n + 3}, end_reason = ${n + 2}, updated_at = ${n + 3}, row_version = row_version + 1
            where {where}
            returning id, device_id, user_id, provider
            """, r => (Id: r.GetGuid(0), Device: r.GetGuid(1), User: r.GetGuid(2), Provider: r.GetString(3)), ct, [.. values, status, reason, now]).ConfigureAwait(false);
        foreach (var t in ended)
        {
            await MobileDevices.RaiseAsync(c, tx, EndedEvent, t.Device, t.User, actor, now, new { user = t.User, token = t.Id, provider = t.Provider, reason }, ct).ConfigureAwait(false);
        }

        return ended.Count;
    }
}

/// <summary>
/// Push tokens of the signed-in phone (contract <see cref="IPushTokenService"/>; slice S1.61b Build item 11; FR-KRN-NTF-08, FR-HRM-NTF-15). A token is accepted only for
/// a provider adapter this host has (none ships: R-716), sealed with the customer's field key and never answered. The same token found on another phone or person
/// is ended there (a phone passed on). Revoking or blocking the phone, and signing out on it, end its tokens.
/// </summary>
public sealed class PushTokenService(
    CurrentDeviceSession device,
    IEnumerable<IPushProvider> providers,
    ITenantConnectionProvider database,
    IFieldEncryptorProvider encryption,
    IClock clock) : IPushTokenService
{
    public async Task<PushTokenView> PutAsync(PushTokenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (user, phone) = Require();
        if (request.Provider is not { } provider || !providers.Any(p => string.Equals(p.Code, provider, StringComparison.Ordinal)))
        {
            throw new SyncRequestException(400, SyncErrors.PushProviderUnknown);
        }

        if (request.Token is not { Length: > 0 and <= 4096 } token || token.Any(ch => ch is < '!' or > '~'))
        {
            throw new SyncRequestException(400, SyncErrors.PushTokenInvalid);
        }

        var now = clock.UtcNow;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var sealedToken = (await encryption.GetAsync(cancellationToken).ConfigureAwait(false)).Encrypt(Encoding.UTF8.GetBytes(token), PushTokenRows.Purpose(phone, provider));
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await PushTokenRows.EndAsync(c, tx, "token_hash = $1 and device_id <> $2 and status = 'active'", "revoked", "moved", user, now, cancellationToken, hash, phone).ConfigureAwait(false);
        var id = await IdentityDb.ScalarAsync<Guid>(c, tx, """
            insert into ntf.push_tokens (id, device_id, user_id, provider, token, token_hash, registered_at, failure_count, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, 0, 'active', $7, $3, $7, $3, 1)
            on conflict (device_id, provider) do update set user_id = excluded.user_id, token = excluded.token, token_hash = excluded.token_hash, registered_at = excluded.registered_at,
                failure_count = 0, status = 'active', ended_at = null, end_reason = null, updated_at = excluded.updated_at, updated_by = excluded.updated_by,
                row_version = ntf.push_tokens.row_version + 1
            returning id
            """, cancellationToken, Guid.CreateVersion7(now), phone, user, provider, sealedToken, hash, now).ConfigureAwait(false);
        await MobileDevices.RaiseAsync(c, tx, PushTokenRows.RegisteredEvent, phone, user, user, now, new { user, token = id, provider }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushTokenView(id, provider, "active", now, null);
    }

    public async Task<IReadOnlyList<PushTokenView>> MineAsync(CancellationToken cancellationToken)
    {
        var (_, phone) = Require();
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        return await NotificationConsumer.ReadAsync(c, null, "select id, provider, status, registered_at, last_used_at from ntf.push_tokens where device_id = $1 order by provider",
            r => new PushTokenView(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4)),
            cancellationToken, phone).ConfigureAwait(false);
    }

    public async Task<bool> RemoveAsync(string provider, CancellationToken cancellationToken)
    {
        var (user, phone) = Require();
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ended = await PushTokenRows.EndAsync(c, tx, "device_id = $1 and provider = $2 and status = 'active'", "revoked", PushTokenRows.SignedOut, user, clock.UtcNow, cancellationToken,
            phone, provider).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ended == 1;
    }

    private (Guid User, Guid Device) Require() =>
        device is { IsDeviceSession: true, UserId: { } u, DeviceId: { } d } ? (u, d) : throw new SyncRequestException(400, SyncErrors.DeviceRequired);
}

/// <summary>
/// Queues push messages from the notification consumer (slice S1.61b Build item 11): one row of <c>ntf.outbound_messages</c> (channel <c>push</c>) per active token of
/// the person, carrying only the event's title key and link in the person's language, never text, amounts or personal data (FR-HRM-NTF-06). The recipient column
/// holds the token row's id, never the token. The dedup key makes a second dispatch add nothing.
/// </summary>
internal static class PushOutbox
{
    public static async Task<int> QueueAsync(NpgsqlConnection c, NpgsqlTransaction tx, string eventCode, Guid? companyId, Guid userId, string language, string? link,
        string dedupBase, DateTimeOffset createdAt, DateTimeOffset now, CancellationToken ct)
    {
        var tokens = await NotificationConsumer.ReadAsync(c, tx, """
            select t.id from ntf.push_tokens t join iam.devices d on d.id = t.device_id
            where t.user_id = $1 and t.status = 'active' and d.user_id = $1 and d.trust_state in ('pending', 'trusted')
            order by t.id
            """, r => r.GetGuid(0), ct, userId).ConfigureAwait(false);
        var queued = 0;
        foreach (var token in tokens)
        {
            var payload = new JsonObject { ["titleKey"] = "notifications.push." + eventCode, ["link"] = link, ["language"] = language };
            queued += await IdentityDb.ExecuteAsync(c, tx, """
                insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, dedup_key, attempts, status, user_id, event_code, company_id, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'push', $3, $4, $5, 0, 'queued', $6, $7, $8, $9, $10, $9, 1)
                on conflict do nothing
                """, ct, Guid.CreateVersion7(now), createdAt, token.ToString("D"), new JsonPayload(payload.ToJsonString()), dedupBase + ":push:" + token.ToString("N"), userId, eventCode,
                companyId, BaselineSeed.SystemUserId, now).ConfigureAwait(false);
        }

        return queued;
    }
}

/// <summary>
/// The job <see cref="SyncCodes.PushSendJob"/> (slice S1.61b Build item 11; FR-KRN-NTF-08): hands queued push messages to the adapter of their token's provider. The
/// provider's answer decides: delivered (sent), invalid or unregistered (the token ends: FR-HRM-NTF-15 "invalid and revoked tokens are marked on provider feedback"),
/// or a temporary failure (tried again, at most five times). A message whose token ended or whose provider this host does not have is marked failed. The token
/// is opened only here, in memory, for the call.
/// </summary>
public sealed class PushSendJob : IJobHandler
{
    private const int MaxAttempts = 5;

    public string Code => SyncCodes.PushSendJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        var providers = sp.GetServices<IPushProvider>().ToDictionary(p => p.Code, StringComparer.Ordinal);
        var encryptor = await sp.GetRequiredService<IFieldEncryptorProvider>().GetAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var due = await NotificationConsumer.ReadAsync(c, null, """
            select m.id, m.created_at, m.attempts, m.payload::text, t.id, t.device_id, t.provider, t.token, t.status
            from ntf.outbound_messages m left join ntf.push_tokens t on t.id::text = m.recipient
            where m.channel = 'push' and m.status = 'queued' and (m.next_attempt_at is null or m.next_attempt_at <= $1)
            order by m.created_at, m.id limit 500
            """, r => (Id: r.GetGuid(0), At: r.GetFieldValue<DateTimeOffset>(1), Attempts: r.GetInt32(2), Payload: r.GetString(3), Token: r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4),
                Device: r.IsDBNull(5) ? Guid.Empty : r.GetGuid(5), Provider: r.IsDBNull(6) ? null : r.GetString(6), Sealed: r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7),
                Status: r.IsDBNull(8) ? null : r.GetString(8)), cancellationToken, now).ConfigureAwait(false);
        int sent = 0, failed = 0, retried = 0;
        foreach (var m in due)
        {
            if (m.Token is not { } tokenId || m.Status != "active" || m.Provider is null || m.Sealed is null || !providers.TryGetValue(m.Provider, out var provider))
            {
                await MarkAsync(c, m.Id, m.At, "failed", m.Attempts, m.Token is null || m.Status != "active" ? "token_ended" : "provider_not_configured", null, now, cancellationToken).ConfigureAwait(false);
                failed++;
                continue;
            }

            PushDelivery result;
            try
            {
                using var payload = JsonDocument.Parse(m.Payload);
                var root = payload.RootElement;
                string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var token = Encoding.UTF8.GetString(encryptor.Decrypt(m.Sealed, PushTokenRows.Purpose(m.Device, m.Provider)));
                result = await provider.SendAsync(new PushMessage(token, Text("titleKey") ?? "notifications.push.generic", Text("link"), Text("language") ?? "en", m.Id), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested && e is not OutOfMemoryException)
            {
                // Review S1.61b L3: one bad message (a token that no longer opens, an adapter's own failure, a timeout) is tried again and given up after five tries;
                // it never stops the queue. The exception text is not kept: it may carry the token.
                result = PushDelivery.Retry;
            }

            var attempts = m.Attempts + 1;
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            switch (result)
            {
                case PushDelivery.Delivered:
                    await MarkAsync(c, m.Id, m.At, "sent", attempts, null, null, now, cancellationToken, tx).ConfigureAwait(false);
                    await IdentityDb.ExecuteAsync(c, tx, "update ntf.push_tokens set last_used_at = $2, failure_count = 0, updated_at = $2, row_version = row_version + 1 where id = $1",
                        cancellationToken, tokenId, now).ConfigureAwait(false);
                    sent++;
                    break;
                case PushDelivery.InvalidToken or PushDelivery.Unregistered:
                    var reason = result == PushDelivery.InvalidToken ? "provider_invalid" : "provider_unregistered";
                    await MarkAsync(c, m.Id, m.At, "failed", attempts, reason, null, now, cancellationToken, tx).ConfigureAwait(false);
                    await PushTokenRows.EndAsync(c, tx, "id = $1 and status = 'active'", "invalid", reason, BaselineSeed.SystemUserId, now, cancellationToken, tokenId).ConfigureAwait(false);
                    failed++;
                    break;
                default:
                    var dead = attempts >= MaxAttempts;
                    await MarkAsync(c, m.Id, m.At, dead ? "dead" : "queued", attempts, "provider_unavailable", dead ? null : now.AddSeconds(30 * Math.Pow(2, attempts)), now, cancellationToken, tx).ConfigureAwait(false);
                    await IdentityDb.ExecuteAsync(c, tx, "update ntf.push_tokens set failure_count = failure_count + 1, updated_at = $2, row_version = row_version + 1 where id = $1",
                        cancellationToken, tokenId, now).ConfigureAwait(false);
                    retried++;
                    break;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"{sent} push message(s) sent, {failed} failed, {retried} to try again.", cancellationToken).ConfigureAwait(false);
    }

    private static Task<int> MarkAsync(NpgsqlConnection c, Guid id, DateTimeOffset createdAt, string status, int attempts, string? error, DateTimeOffset? next, DateTimeOffset now, CancellationToken ct,
        NpgsqlTransaction? tx = null) =>
        IdentityDb.ExecuteAsync(c, tx, """
            update ntf.outbound_messages set status = $3, attempts = $4, error = $5, next_attempt_at = $6, updated_at = $7, updated_by = $8, row_version = row_version + 1
            where id = $1 and created_at = $2
            """, ct, id, createdAt, status, attempts, error, next, now, BaselineSeed.SystemUserId);
}
