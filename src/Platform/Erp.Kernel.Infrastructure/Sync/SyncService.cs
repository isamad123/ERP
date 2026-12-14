using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Sync;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// The delta sync of the signed-in phone (contract <see cref="ISyncService"/>; slice S1.61b Build item 9; FR-KRN-SYN-02, SYN-05, SYN-11, FR-HRM-API-09). The position is a
/// sealed, stateless token (the customer's field key, purpose <c>itg.sync.token</c>: tampering is detected, another customer cannot read it): person, phone, entity,
/// the last (changed at, id) sent, when it was issued and a fingerprint of what the person may hold. A token of another person, phone or entity is refused; an
/// expired one, or one whose fingerprint no longer matches (roles or the source's scope key changed), starts the entity again with <c>reset</c>, so rows that left
/// the scope are dropped by the phone.
/// </summary>
public sealed class SyncService(
    CurrentDeviceSession device,
    IEnumerable<IMobileSyncSource> sources,
    MobileCommandCatalog catalog,
    IPermissionChecker permissions,
    AccessEngine access,
    IFieldEncryptorProvider encryption,
    ITenantConnectionProvider database,
    ISettings settings,
    IClock clock) : ISyncService
{
    private const string TokenPurpose = "itg.sync.token";

    public async Task<IReadOnlyList<SyncEntityView>> EntitiesAsync(CancellationToken cancellationToken)
    {
        Require();
        var pageSize = await IntAsync(KernelSettingKeys.ItgSyncPageSize, 200, cancellationToken).ConfigureAwait(false);
        var list = new List<SyncEntityView>();
        foreach (var source in sources.OrderBy(s => s.Entity, StringComparer.Ordinal))
        {
            var spec = Spec(source);
            list.Add(new SyncEntityView(source.Entity, spec.Conflict, await permissions.HasPermissionAsync(source.ReadPermission, cancellationToken).ConfigureAwait(false),
                Math.Min(pageSize, source.MaxPageSize ?? pageSize)));
        }

        return list;
    }

    public async Task<SyncPage> PageAsync(string entity, string? token, int? limit, CancellationToken cancellationToken)
    {
        var (user, phone) = Require();
        var source = sources.FirstOrDefault(s => string.Equals(s.Entity, entity, StringComparison.Ordinal)) ?? throw new SyncRequestException(404, SyncErrors.EntityUnknown);
        _ = Spec(source);
        if (!await permissions.HasPermissionAsync(source.ReadPermission, cancellationToken).ConfigureAwait(false))
        {
            throw new SyncRequestException(403, "errors.access.forbidden");
        }

        var now = clock.UtcNow;
        var maxAge = await IntAsync(KernelSettingKeys.ItgSyncMaxAgeDays, 90, cancellationToken).ConfigureAwait(false);
        var setting = await IntAsync(KernelSettingKeys.ItgSyncPageSize, 200, cancellationToken).ConfigureAwait(false);
        var size = Math.Clamp(Math.Min(limit is > 0 ? limit.Value : setting, Math.Min(setting, source.MaxPageSize ?? setting)), 1, 1000);
        var scope = await ScopeAsync(source, user, cancellationToken).ConfigureAwait(false);
        var encryptor = await encryption.GetAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset? after = null;
        var afterId = Guid.Empty;
        var reset = token is null;
        if (token is not null)
        {
            var payload = Open(encryptor, token) ?? throw new SyncRequestException(400, SyncErrors.TokenInvalid);
            switch (SyncTokens.Judge(payload, user, phone, entity, scope, now, maxAge))
            {
                case SyncTokenVerdict.Invalid:
                    throw new SyncRequestException(400, SyncErrors.TokenInvalid);
                case SyncTokenVerdict.Continue:
                    after = payload.Watermark == DateTimeOffset.MinValue ? null : payload.Watermark;
                    afterId = payload.LastId;
                    break;
                default:
                    reset = true;
                    break;
            }
        }

        var rows = await source.ReadAsync(new SyncQuery(user, after, afterId, size + 1, now.AddDays(-maxAge)), cancellationToken).ConfigureAwait(false);
        var page = rows.Take(size).ToList();
        if (page.Zip(page.Skip(1)).Any(p => Compare(p.First.ChangedAt, p.First.Id, p.Second.ChangedAt, p.Second.Id) >= 0)
            || (after is { } a && page.Count > 0 && Compare(page[0].ChangedAt, page[0].Id, a, afterId) <= 0))
        {
            throw new InvalidOperationException($"Sync source {entity} answered rows out of order or not after the position.");
        }

        var last = page.Count > 0 ? (page[^1].ChangedAt, page[^1].Id) : (after ?? DateTimeOffset.MinValue, afterId);
        var more = rows.Count > size;
        if (!more)
        {
            // Review S1.61b M1: a change becomes visible only when its transaction commits, which can be after a later change was sent. On the last page the
            // position never passes "now minus the overlap", so the next call sends again the changes of that window (the app applies a row it has as the same
            // row). A full page keeps its exact position, so paging through a backlog always moves on.
            var settle = await IntAsync(KernelSettingKeys.ItgSyncSettleSeconds, 120, cancellationToken).ConfigureAwait(false);
            last = SyncTokens.Settled(last.Item1, last.Item2, now.AddSeconds(-settle));
        }

        var next = Seal(encryptor, new SyncTokenPayload(SyncTokens.CurrentVersion, user, phone, entity, last.Item1, last.Item2, now, scope));
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            await IdentityDb.ExecuteAsync(c, null, "update iam.devices set last_sync_at = $2 where id = $1", cancellationToken, phone, now).ConfigureAwait(false);
        }

        return new SyncPage(entity, reset, [.. page.Select(r => new SyncRowView(r.Id, r.ChangedAt, r.Removed, r.Removed ? null : SyncShaping.Shape(r, source)))],
            next, more, now);
    }

    public async Task<IReadOnlyList<ClientActionReceipt>> ReceiptsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var (_, phone) = Require();
        var wanted = keys.Where(IdempotencyKeys.Valid).Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0 || keys.Count > 100)
        {
            throw new SyncRequestException(400, SyncErrors.KeyInvalid);
        }

        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await ClientActionRows.ReadAsync(c, null, """
            select idempotency_key, command, outcome, result_ref, error_code, received_at, captured_at, device_time, clock_skew_seconds, conflict_rule, response_status, request_hash
            from itg.client_actions where device_id = $1 and idempotency_key = any($2) order by received_at, idempotency_key
            """, cancellationToken, phone, wanted).ConfigureAwait(false);
        return [.. rows.Select(r => r.Receipt)];
    }

    private (Guid User, Guid Device) Require() =>
        device is { IsDeviceSession: true, UserId: { } u, DeviceId: { } d } ? (u, d) : throw new SyncRequestException(400, SyncErrors.DeviceRequired);

    private SyncEntitySpec Spec(IMobileSyncSource source) =>
        catalog.Entity(source.Entity) ?? throw new InvalidOperationException($"Sync source {source.Entity} has no entity in a mobile manifest (its conflict rule is declared there).");

    /// <summary>The fingerprint of what the person may hold: their roles and grants today and the source's own scope key.</summary>
    private async Task<string> ScopeAsync(IMobileSyncSource source, Guid user, CancellationToken ct)
    {
        var roles = (await access.RoleIdsAsync(ct).ConfigureAwait(false)).Order().Select(r => r.ToString("N"));
        var grants = (await access.GrantsAsync(ct).ConfigureAwait(false)).Select(g => g.Code + ":" + string.Join(',', g.Companies?.Select(x => x.ToString("N")) ?? ["*"]));
        var key = await source.ScopeKeyAsync(user, ct).ConfigureAwait(false);
        var text = string.Join('\n', roles) + "\n--\n" + string.Join('\n', grants) + "\n--\n" + key;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    private static int Compare(DateTimeOffset at1, Guid id1, DateTimeOffset at2, Guid id2)
    {
        var c = at1.CompareTo(at2);
        return c != 0 ? c : id1.CompareTo(id2);
    }

    private static string Seal(IFieldEncryptor encryptor, SyncTokenPayload payload) =>
        System.Buffers.Text.Base64Url.EncodeToString(encryptor.Encrypt(JsonSerializer.SerializeToUtf8Bytes(payload), TokenPurpose));

    private static SyncTokenPayload? Open(IFieldEncryptor encryptor, string token)
    {
        if (token.Length is 0 or > 2048)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SyncTokenPayload>(encryptor.Decrypt(System.Buffers.Text.Base64Url.DecodeFromChars(token), TokenPurpose));
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<int> IntAsync(string key, int fallback, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : fallback;
    }
}
