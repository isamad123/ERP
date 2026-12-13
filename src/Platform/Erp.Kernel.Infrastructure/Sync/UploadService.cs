using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>The SQL and file keys of chunked uploads (slice S1.61b Build item 10).</summary>
internal static class UploadRows
{
    public const string Columns = "id, status, declared_size, chunk_size, chunk_count, received_bytes, chunk_hashes::text, expires_at, file_id, end_reason, owner_type, owner_ref, file_name, document_type, is_sensitive, declared_sha256";

    public sealed record Row(Guid Id, string Status, long DeclaredSize, int ChunkSize, int ChunkCount, long ReceivedBytes, string?[] Hashes, DateTimeOffset ExpiresAt, Guid? FileId,
        string? EndReason, string OwnerType, Guid OwnerRef, string FileName, string? DocumentType, bool IsSensitive, string DeclaredSha256)
    {
        public UploadView View() => new(Id, Status, DeclaredSize, ChunkSize, ChunkCount, ReceivedBytes, Status == "open" ? ChunkMath.Missing(Hashes) : [], ExpiresAt, FileId, EndReason);
    }

    /// <summary>The store key of one chunk: apart from the attachment files, under the customer's own part of the store.</summary>
    public static string ChunkKey(string tenantCode, Guid id, int index) => $"tenants/{tenantCode}/uploads/{id:N}/{index}";

    public static string Purpose(Guid id, int index) => $"itg.upload_sessions:{id:D}:{index}";

    public static async Task<Row?> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, Guid? deviceId, bool forUpdate, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, $"select {Columns} from itg.upload_sessions where id = $1 and ($2::uuid is null or device_id = $2){(forUpdate ? " for update" : string.Empty)}", id, deviceId);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var hashes = JsonSerializer.Deserialize<string?[]>(r.GetString(6)) ?? [];
        return new Row(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetInt32(3), r.GetInt32(4), r.GetInt64(5), hashes, r.GetFieldValue<DateTimeOffset>(7),
            r.IsDBNull(8) ? null : r.GetGuid(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetGuid(11), r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13),
            r.GetBoolean(14), r.GetString(15));
    }

    public static Task EndAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, string status, string reason, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "update itg.upload_sessions set status = $2, end_reason = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1",
            ct, id, status, reason, now, actor);

    public static async Task DeleteChunksAsync(IFileStore store, string tenantCode, Row row)
    {
        for (var i = 0; i < row.ChunkCount; i++)
        {
            if (row.Hashes.ElementAtOrDefault(i) is not null)
            {
                await store.DeleteAsync(ChunkKey(tenantCode, row.Id, i), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Chunked, resumable uploads of the signed-in phone (contract <see cref="IUploadService"/>; slice S1.61b Build item 10; FR-KRN-SYN-07, FR-KRN-DOC-13, FR-HRM-OFF-13).
/// Opening checks that the person may attach files to the record and that the size fits the attachment limit, and records the receipt of the command in the same
/// transaction. Each chunk is sealed with the customer's field key before it reaches the file store; a chunk sent again with the same checksum changes nothing, with
/// another one is refused. Completing checks the size and SHA-256 of the whole file and hands it to the attachment service, whose kind, size, scan and
/// sensitive-file rules apply unchanged; the chunks are then removed.
/// </summary>
public sealed class UploadService(
    CurrentDeviceSession device,
    IClientActions actions,
    ITenantConnectionProvider database,
    ITenantContext tenant,
    IEnumerable<IAttachmentOwner> owners,
    IAttachmentUploader uploader,
    IFileStore store,
    IFieldEncryptorProvider encryption,
    ISettings settings,
    IClock clock) : IUploadService
{
    public async Task<(UploadView Upload, ClientActionReceipt Receipt)> OpenAsync(UploadOpenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (user, phone) = Require();
        if (string.IsNullOrWhiteSpace(request.OwnerType) || request.OwnerType.Length > 100 || request.OwnerId is not { } ownerId || ownerId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.FileName) || request.FileName.Length > 255 || request.FileName.IndexOfAny(['/', '\\', '\0']) >= 0
            || request.Size <= 0 || !ChunkMath.ValidSha256(request.Sha256) || request.DocumentType is { Length: > 40 })
        {
            throw new SyncRequestException(400, SyncErrors.UploadInvalid);
        }

        var owner = owners.FirstOrDefault(o => string.Equals(o.OwnerType, request.OwnerType, StringComparison.Ordinal)) ?? throw new SyncRequestException(400, DocumentErrors.UnknownOwner);
        var access = await owner.AccessAsync(ownerId, cancellationToken).ConfigureAwait(false);
        if (access is null)
        {
            throw new SyncRequestException(404, DocumentErrors.NotFound);
        }

        if (!access.CanWrite)
        {
            throw new SyncRequestException(403, DocumentErrors.Forbidden);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var limits = await DocumentSettings.LoadAsync(c, access.CompanyId, user, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        if (request.Size > limits.MaxBytes)
        {
            throw new SyncRequestException(413, SyncErrors.UploadTooLarge);
        }

        var chunk = await IntAsync(KernelSettingKeys.ItgUploadChunkBytes, 262144, cancellationToken).ConfigureAwait(false);
        var hours = await IntAsync(KernelSettingKeys.ItgUploadExpiryHours, 24, cancellationToken).ConfigureAwait(false);
        var count = ChunkMath.Count(request.Size, chunk);
        var id = Guid.CreateVersion7(now);
        var hashes = new JsonArray([.. Enumerable.Range(0, count).Select(_ => (JsonNode?)null)]);
        var maxOpen = await IntAsync(KernelSettingKeys.ItgUploadMaxOpenPerDevice, 10, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from iam.devices where id = $1 for update", cancellationToken, phone).ConfigureAwait(false); // one phone's opens one at a time
        if (await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from itg.upload_sessions where device_id = $1 and status = 'open' and expires_at > $2", cancellationToken, phone, now)
                .ConfigureAwait(false) >= maxOpen)
        {
            throw new SyncRequestException(429, SyncErrors.UploadLimit); // review S1.61b L5
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.upload_sessions (id, device_id, user_id, owner_type, owner_ref, file_name, document_type, is_sensitive, declared_size, declared_sha256, chunk_size, chunk_count,
                chunk_hashes, received_bytes, expires_at, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, 0, $14, 'open', $15, $3, $15, $3, 1)
            """, cancellationToken, id, phone, user, request.OwnerType, ownerId, request.FileName.Trim(), request.DocumentType, request.IsSensitive, request.Size, request.Sha256, chunk, count,
            new JsonPayload(hashes.ToJsonString()), now.AddHours(hours), now).ConfigureAwait(false);
        var receipt = await actions.RecordAsync(tx, ClientActionResult.Accepted(id.ToString("D"), 201), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ((await UploadRows.FindAsync(c, null, id, phone, false, cancellationToken).ConfigureAwait(false))!.View(), receipt);
    }

    public async Task<UploadView> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var (_, phone) = Require();
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        return (await UploadRows.FindAsync(c, null, id, phone, false, cancellationToken).ConfigureAwait(false) ?? throw NotFound()).View();
    }

    public async Task<UploadView> PutChunkAsync(Guid id, int index, string? sha256, byte[] content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (user, phone) = Require();
        if (!ChunkMath.ValidSha256(sha256))
        {
            throw new SyncRequestException(400, SyncErrors.UploadInvalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await OpenRowAsync(c, tx, id, phone, user, now, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexStringLower(SHA256.HashData(content));
        switch (ChunkMath.Judge(row.DeclaredSize, row.ChunkSize, index, content.LongLength, row.Hashes.ElementAtOrDefault(index), sha256!, actual))
        {
            case ChunkVerdict.OutOfRange:
                throw new SyncRequestException(400, SyncErrors.ChunkOutOfRange);
            case ChunkVerdict.WrongLength:
                throw new SyncRequestException(400, SyncErrors.ChunkLength);
            case ChunkVerdict.BadChecksum:
                throw new SyncRequestException(422, SyncErrors.UploadChecksum);
            case ChunkVerdict.Mismatch:
                throw new SyncRequestException(409, SyncErrors.ChunkMismatch);
            case ChunkVerdict.AlreadyHave:
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return row.View();
        }

        var encryptor = await encryption.GetAsync(cancellationToken).ConfigureAwait(false);
        await store.PutAsync(UploadRows.ChunkKey(tenant.TenantCode, id, index), encryptor.Encrypt(content, UploadRows.Purpose(id, index)), cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.upload_sessions set chunk_hashes = jsonb_set(chunk_hashes, array[$2::text], to_jsonb($3::text)), received_bytes = received_bytes + $4,
                updated_at = $5, updated_by = $6, row_version = row_version + 1
            where id = $1
            """, cancellationToken, id, index.ToString(System.Globalization.CultureInfo.InvariantCulture), actual, content.LongLength, now, user).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (await UploadRows.FindAsync(c, null, id, phone, false, cancellationToken).ConfigureAwait(false))!.View();
    }

    public async Task<UploadView> CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var (user, phone) = Require();
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await UploadRows.FindAsync(c, tx, id, phone, true, cancellationToken).ConfigureAwait(false) ?? throw NotFound();
        if (row.Status == "complete")
        {
            return row.View(); // a second completion answers the same file
        }

        row = await OpenRowAsync(c, tx, id, phone, user, now, cancellationToken).ConfigureAwait(false);
        if (ChunkMath.Missing(row.Hashes).Count > 0)
        {
            throw new SyncRequestException(409, SyncErrors.UploadIncomplete);
        }

        var encryptor = await encryption.GetAsync(cancellationToken).ConfigureAwait(false);
        using var whole = new MemoryStream((int)Math.Min(row.DeclaredSize, int.MaxValue));
        for (var i = 0; i < row.ChunkCount; i++)
        {
            var sealedChunk = await store.GetAsync(UploadRows.ChunkKey(tenant.TenantCode, id, i), cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Chunk {i} of upload {id} is missing from the file store.");
            var plain = encryptor.Decrypt(sealedChunk, UploadRows.Purpose(id, i));
            await whole.WriteAsync(plain, cancellationToken).ConfigureAwait(false);
        }

        var bytes = whole.ToArray();
        var reason = bytes.LongLength != row.DeclaredSize ? "size_mismatch"
            : !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), row.DeclaredSha256, StringComparison.Ordinal) ? "checksum_mismatch"
            : null;
        if (reason is not null)
        {
            await EndAsync(c, tx, row, "aborted", reason, user, now, cancellationToken).ConfigureAwait(false);
            throw new SyncRequestException(422, SyncErrors.UploadChecksum);
        }

        AttachmentInfo file;
        try
        {
            file = await uploader.UploadAsync(new AttachmentUpload(row.OwnerType, row.OwnerRef, row.FileName, bytes, row.DocumentType, null, row.IsSensitive, null), cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException e)
        {
            await EndAsync(c, tx, row, "aborted", "refused", user, now, cancellationToken).ConfigureAwait(false);
            throw new SyncRequestException(e.Status, e.ErrorKey);
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.upload_sessions set status = 'complete', file_id = $2, completed_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1
            """, cancellationToken, id, file.Id, now, user).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await UploadRows.DeleteChunksAsync(store, tenant.TenantCode, row).ConfigureAwait(false);
        return (await UploadRows.FindAsync(c, null, id, phone, false, cancellationToken).ConfigureAwait(false))!.View();
    }

    public async Task<UploadView> AbortAsync(Guid id, CancellationToken cancellationToken)
    {
        var (user, phone) = Require();
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await UploadRows.FindAsync(c, tx, id, phone, true, cancellationToken).ConfigureAwait(false) ?? throw NotFound();
        if (row.Status == "open")
        {
            await EndAsync(c, tx, row, "aborted", "aborted", user, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return (await UploadRows.FindAsync(c, null, id, phone, false, cancellationToken).ConfigureAwait(false))!.View();
    }

    /// <summary>The phone's open upload, locked; an expired one is ended first and refused.</summary>
    private async Task<UploadRows.Row> OpenRowAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, Guid phone, Guid user, DateTimeOffset now, CancellationToken ct)
    {
        var row = await UploadRows.FindAsync(c, tx, id, phone, true, ct).ConfigureAwait(false) ?? throw NotFound();
        if (row.Status == "open" && row.ExpiresAt <= now)
        {
            await EndAsync(c, tx, row, "expired", "expired", user, now, ct).ConfigureAwait(false);
            throw new SyncRequestException(409, SyncErrors.UploadClosed);
        }

        return row.Status == "open" ? row : throw new SyncRequestException(409, SyncErrors.UploadClosed);
    }

    /// <summary>Ends an upload (its own commit) and removes the chunks it had.</summary>
    private async Task EndAsync(NpgsqlConnection c, NpgsqlTransaction tx, UploadRows.Row row, string status, string reason, Guid user, DateTimeOffset now, CancellationToken ct)
    {
        await UploadRows.EndAsync(c, tx, row.Id, status, reason, user, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await UploadRows.DeleteChunksAsync(store, tenant.TenantCode, row).ConfigureAwait(false);
    }

    private (Guid User, Guid Device) Require() =>
        device is { IsDeviceSession: true, UserId: { } u, DeviceId: { } d } ? (u, d) : throw new SyncRequestException(400, SyncErrors.DeviceRequired);

    private static SyncRequestException NotFound() => new(404, DocumentErrors.NotFound);

    private async Task<int> IntAsync(string key, int fallback, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : fallback;
    }
}

/// <summary>
/// The hourly job <see cref="SyncCodes.UploadExpiryJob"/> (slice S1.61b Build item 10): uploads still open after their time are ended as expired and their chunks
/// removed from the file store.
/// </summary>
public sealed class UploadExpiryJob : IJobHandler
{
    public string Code => SyncCodes.UploadExpiryJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        var tenant = sp.GetRequiredService<ITenantContext>().TenantCode;
        var store = sp.GetRequiredService<IFileStore>();
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var ids = await Access.ApiClientService.ReadAsync(c, null, "select id from itg.upload_sessions where status = 'open' and expires_at <= $1 order by expires_at limit 1000",
            r => r.GetGuid(0), cancellationToken, now).ConfigureAwait(false);
        var ended = 0;
        foreach (var id in ids)
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var row = await UploadRows.FindAsync(c, tx, id, null, true, cancellationToken).ConfigureAwait(false);
            if (row is null || row.Status != "open")
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            await UploadRows.EndAsync(c, tx, id, "expired", "expired", Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await UploadRows.DeleteChunksAsync(store, tenant, row).ConfigureAwait(false);
            ended++;
        }

        await job.LogAsync("info", $"{ended} unfinished upload(s) ended.", cancellationToken).ConfigureAwait(false);
    }
}
