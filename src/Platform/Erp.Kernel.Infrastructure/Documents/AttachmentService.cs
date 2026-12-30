using System.Globalization;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Application.Documents;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Attachments of records (slice S1.11c1 Build items 17 and 18; KRN-DOC-01 to KRN-DOC-03, KRN-DOC-02, KRN-WFL-07, rulings
/// Q20 to Q23). Files follow their record: the record's owner says who may read and who may change it, and everything here
/// asks the owner first. Content is checked (size, real type), encrypted with the customer's file key and stored under the
/// customer's prefix; the row, its change-log entry and the storage-limit check go together. A download needs a clean file
/// (when scanning is required); downloads of sensitive files are in the access log. Delete hides; retention removes content.
/// </summary>
public sealed class AttachmentService(
    ITenantConnectionProvider tenant,
    ITenantContext tenantContext,
    IClock clock,
    ICurrentActor actor,
    IAuditContext audit,
    IPermissionChecker permissions,
    IEnumerable<IAttachmentOwner> owners,
    IFileStore store,
    FileEncryption encryption,
    FileScanning scanning,
    ICurrentLicence licence,
    ICallerAccess caller,
    IEnumerable<IRestrictedAuditEntities> restricted,
    Erp.Kernel.Contracts.Identity.IDeviceSessionGate? deviceGate = null) : IAttachmentService
{
    private const long BytesPerGb = 1024L * 1024 * 1024;

    /// <summary>How many files the search for a file to hold shows, and how many it looks at.</summary>
    private const int HoldableShown = 50;
    private const int HoldableLookedAt = 300;

    /// <summary>How many blocked files the list shows, newest first.</summary>
    private const int BlockedShown = 100;

    /// <summary>Kinds of records a module keeps from everybody but its designated readers: their files are named and held only by that module (S1.97, R-3094).</summary>
    private readonly HashSet<string> _confidential = restricted.SelectMany(r => r.EntityTypes).ToHashSet(StringComparer.Ordinal);

    public async Task<AttachmentInfo> UploadAsync(AttachmentUpload upload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upload);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var access = await OwnerAccessAsync(upload.OwnerType, upload.OwnerId, cancellationToken).ConfigureAwait(false);
        Require(access.CanWrite, DocumentErrors.Forbidden, 403);
        var now = clock.UtcNow;
        var settings = await DocumentSettings.LoadAsync(c, access.CompanyId, actor.UserId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(upload.FileName) || upload.FileName.Length > 255 || upload.FileName.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new DocumentException(DocumentErrors.Invalid);
        }

        if (upload.Content.Length == 0)
        {
            throw new DocumentException(DocumentErrors.Empty);
        }

        if (upload.Content.Length > settings.MaxBytes)
        {
            throw new DocumentException(DocumentErrors.TooLarge, 413);
        }

        var type = FileValidation.Detect(upload.Content, upload.FileName);
        if (type is null || !settings.AllowedTypes.Contains(type))
        {
            throw new DocumentException(DocumentErrors.TypeNotAllowed, 415);
        }

        // S1.67a (CR-151, FR-HRM-TFA-64, R-999): an owner whose photographs must not keep their metadata (a phone camera writes the position there) gets them
        // without it; a picture whose metadata cannot be read for certain is refused rather than stored as it is.
        var uploadOwner = owners.FirstOrDefault(o => string.Equals(o.OwnerType, upload.OwnerType, StringComparison.Ordinal));
        if (type is "jpeg" or "png" && uploadOwner is IImageMetadataStrippingOwner { StripsImageMetadata: true })
        {
            upload = upload with { Content = Erp.Kernel.Application.Documents.ImageMetadata.Strip(type, upload.Content) ?? throw new DocumentException(DocumentErrors.Invalid) };
        }

        // S1.67a (R-999): an owner whose files are evidence keeps every one sensitive, so each read of it is access-logged whatever the uploader sent.
        if (AlwaysSensitive(upload.OwnerType))
        {
            upload = upload with { IsSensitive = true };
        }

        // G9 (R-3309): the record says what kind of paper its files are, not whoever uploads one; so the rules of keeping reach them.
        if (uploadOwner is ITypedFilesOwner typed && await typed.DocumentTypeAsync(upload.OwnerId, cancellationToken).ConfigureAwait(false) is { } paper)
        {
            upload = upload with { DocumentType = paper };
        }

        FileRow? previous = null;
        if (upload.ReplacesFileId is { } replaces)
        {
            previous = await FileRows.FindAsync(c, null, replaces, cancellationToken).ConfigureAwait(false);
            if (previous is null || previous.OwnerType != upload.OwnerType || previous.OwnerId != upload.OwnerId || previous.Status == FileStatuses.Deleted)
            {
                throw new DocumentException(DocumentErrors.NotFound, 404);
            }

            if (await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.files n where n.previous_file_id = $1 and n.status <> 'deleted')", cancellationToken, previous.Id).ConfigureAwait(false))
            {
                throw new DocumentException(DocumentErrors.Invalid); // only the newest version can be replaced
            }

            // A signed copy is never replaced: a correction is a new document (re-check of review S1.74 part c2, R2).
            if (await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.generated_documents g where g.file_id = $1 and g.signed_from_id is not null)", cancellationToken, previous.Id).ConfigureAwait(false))
            {
                throw new DocumentException(DocumentErrors.Invalid, 409);
            }
        }

        if (previous is not null)
        {
            await RequireOwnAsync(c, upload.OwnerType, previous.Id, cancellationToken).ConfigureAwait(false);
        }

        await EnsureRoomAsync(c, upload.Content.Length, cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        var key = $"{TenantFileKeys.Prefix(tenantContext.TenantCode)}/{id:N}";
        await store.PutAsync(key, await encryption.EncryptAsync(id, upload.Content, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var status = settings.ScanRequired ? FileStatuses.Uploading : FileStatuses.Clean;
        var expiresOn = upload.ExpiresOn ?? previous?.ExpiresOn;
        try
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // A new version keeps the attachment's legal hold and, for the same expiry date, its reminder progress (CR-051).
            var hold = previous is null ? (Held: false, Reason: null) : await FileRows.ChainHoldAsync(c, tx, previous.Id, cancellationToken).ConfigureAwait(false);
            var reminded = previous is not null && previous.ExpiresOn == expiresOn ? previous.ExpiryRemindedDays : null;
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, previous_file_id, document_type, expires_on,
                    is_sensitive, status, legal_hold, legal_hold_reason, expiry_reminded_days, key_version, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $20, $21, 1)
                """, cancellationToken, id, access.CompanyId, upload.OwnerType, upload.OwnerId, upload.FileName.Trim(), FileValidation.ContentTypeOf(type, upload.FileName), (long)upload.Content.Length,
                FileValidation.Checksum(upload.Content), key, (previous?.VersionNo ?? 0) + 1, previous?.Id, upload.DocumentType ?? previous?.DocumentType, expiresOn,
                upload.IsSensitive || previous?.IsSensitive == true, status, hold.Held, hold.Reason, reminded, TenantFileKeys.KeyVersion, now, actor.UserId).ConfigureAwait(false);
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            await Log(c, tx, row, "create", [("file_name", null, row.FileName), ("version_no", null, row.VersionNo), ("owner_type", null, row.OwnerType), ("owner_id", null, row.OwnerId), ("size_bytes", null, row.SizeBytes), ("status", null, row.Status), ("legal_hold", null, row.LegalHold)], now, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (IsNewerVersionRace(e))
        {
            await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw new DocumentException(DocumentErrors.Invalid, 409); // someone else replaced the same version first
        }
        catch
        {
            await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (settings.ScanRequired)
        {
            await scanning.ScanAsync(c, id, actor.UserId, cancellationToken).ConfigureAwait(false);
        }

        return (await FileRows.FindAsync(c, null, id, cancellationToken).ConfigureAwait(false))!.ToInfo();
    }

    public async Task<IReadOnlyList<AttachmentInfo>> ListAsync(string ownerType, Guid ownerId, CancellationToken cancellationToken)
    {
        var access = await OwnerAccessAsync(ownerType, ownerId, cancellationToken).ConfigureAwait(false);
        Require(access.CanRead, DocumentErrors.NotFound, 404);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            select {FileRows.Columns} from doc.files f
            where f.owner_type = $1 and f.owner_id = $2 and f.status <> 'deleted' and f.archived_at is null and {FileRows.IsHead} and ($3 or not (f.is_sensitive or $4))
            order by f.created_at desc, f.id
            """, FileRows.Read, cancellationToken, ownerType, ownerId, access.CanReadSensitive, AlwaysSensitive(ownerType)).ConfigureAwait(false);
        return [.. rows.Select(r => Marked(r).ToInfo())];
    }

    public async Task<AttachmentInfo?> GetAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var file = await ReadableAsync(c, fileId, cancellationToken).ConfigureAwait(false);
        return file?.ToInfo();
    }

    public async Task<IReadOnlyList<AttachmentInfo>> VersionsAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var file = await ReadableAsync(c, fileId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        var access = await OwnerAccessAsync(file.OwnerType, file.OwnerId, cancellationToken).ConfigureAwait(false);

        // Each version answers for itself: a sensitive version needs the sensitive right, an archived one is hidden as in
        // the list (S1.11c1 review finding 9, CR-051). The version asked for is always shown (it was readable above).
        var rows = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            with recursive older as (
                select id, previous_file_id from doc.files where id = $1
                union all select p.id, p.previous_file_id from doc.files p join older o on o.previous_file_id = p.id),
            newer as (
                select id from doc.files where id = $1
                union all select n.id from doc.files n join newer w on n.previous_file_id = w.id)
            select {FileRows.Columns} from doc.files f where f.id in (select id from older union select id from newer) and f.status <> 'deleted'
              and (f.id = $1 or (($2 or not (f.is_sensitive or $3)) and f.archived_at is null))
            order by f.version_no desc
            """, FileRows.Read, cancellationToken, fileId, access.CanReadSensitive, AlwaysSensitive(file.OwnerType)).ConfigureAwait(false);
        return [.. rows.Select(r => Marked(r).ToInfo())];
    }

    public async Task<AttachmentContent> DownloadAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var file = await ReadableAsync(c, fileId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        if (file.Status != FileStatuses.Clean || file.StorageKey == FileStatuses.PurgedKey)
        {
            throw new DocumentException(DocumentErrors.NotReady, 409);
        }

        var stored = await store.GetAsync(file.StorageKey, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        var content = await encryption.DecryptAsync(file.Id, stored, cancellationToken).ConfigureAwait(false);
        if (FileValidation.Checksum(content) != file.Checksum)
        {
            throw new InvalidOperationException($"The stored content of file {file.Id} does not match its checksum.");
        }

        if (file.IsSensitive)
        {
            await AuditDb.AppendAccessAsync(c, actor.UserId, "doc.files", file.Id, ["content"], "view", 1, audit.CorrelationId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }

        return new AttachmentContent(file.FileName, file.ContentType, content);
    }

    public async Task<AttachmentInfo> RestoreAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The source must be readable by the caller, sensitive versions included (S1.11c1 review finding 9, CR-051).
        var source = await ReadableAsync(c, fileId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        var access = await OwnerAccessAsync(source.OwnerType, source.OwnerId, cancellationToken).ConfigureAwait(false);
        Require(access.CanWrite, DocumentErrors.Forbidden, 403);
        await RequireOwnAsync(c, source.OwnerType, fileId, cancellationToken).ConfigureAwait(false);
        if (source.Status != FileStatuses.Clean || source.StorageKey == FileStatuses.PurgedKey)
        {
            throw new DocumentException(DocumentErrors.NotReady, 409);
        }

        var heads = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            select {FileRows.Columns} from doc.files f where f.id in (select unnest($1::uuid[])) and f.status <> 'deleted' and {FileRows.IsHead}
            """, FileRows.Read, cancellationToken, (await FileRows.ChainAsync(c, null, fileId, cancellationToken).ConfigureAwait(false)).ToArray()).ConfigureAwait(false);
        if (heads.Count != 1)
        {
            throw new DocumentException(DocumentErrors.Invalid, 409); // the versions are changing at this moment (finding 5)
        }

        var head = heads[0];
        if (head.Id == source.Id)
        {
            throw new DocumentException(DocumentErrors.Invalid); // already the current version
        }

        var content = await encryption.DecryptAsync(source.Id, await store.GetAsync(source.StorageKey, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404), cancellationToken).ConfigureAwait(false);
        await EnsureRoomAsync(c, content.Length, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var key = $"{TenantFileKeys.Prefix(tenantContext.TenantCode)}/{id:N}";
        await store.PutAsync(key, await encryption.EncryptAsync(id, content, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Like a new upload: the attachment's legal hold carries over, and reminder progress when the expiry date stays (CR-051).
            var hold = await FileRows.ChainHoldAsync(c, tx, head.Id, cancellationToken).ConfigureAwait(false);
            var reminded = head.ExpiresOn == source.ExpiresOn ? head.ExpiryRemindedDays : null;
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, previous_file_id, document_type, expires_on,
                    is_sensitive, status, legal_hold, legal_hold_reason, expiry_reminded_days, key_version, scanned_at, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, 'clean', $15, $16, $17, $18, $19, $20, $21, $20, $21, 1)
                """, cancellationToken, id, source.CompanyId, source.OwnerType, source.OwnerId, source.FileName, source.ContentType, source.SizeBytes, source.Checksum, key, head.VersionNo + 1, head.Id,
                source.DocumentType, source.ExpiresOn, source.IsSensitive || head.IsSensitive, hold.Held, hold.Reason, reminded, TenantFileKeys.KeyVersion, source.ScannedAt, now, actor.UserId).ConfigureAwait(false);
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            await Log(c, tx, row, "create", [("file_name", null, row.FileName), ("version_no", null, row.VersionNo), ("restored_from", null, source.Id), ("status", null, row.Status), ("legal_hold", null, row.LegalHold)], now, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (IsNewerVersionRace(e))
        {
            await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw new DocumentException(DocumentErrors.Invalid, 409);
        }
        catch
        {
            await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return (await FileRows.FindAsync(c, null, id, cancellationToken).ConfigureAwait(false))!.ToInfo();
    }

    public async Task DeleteAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var file = await ReadableAsync(c, fileId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        var access = await OwnerAccessAsync(file.OwnerType, file.OwnerId, cancellationToken).ConfigureAwait(false);
        Require(access.CanWrite, DocumentErrors.Forbidden, 403);
        await RequireOwnAsync(c, file.OwnerType, fileId, cancellationToken).ConfigureAwait(false);
        var chain = (await FileRows.ChainAsync(c, null, fileId, cancellationToken).ConfigureAwait(false)).ToArray();
        if (await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.files where id = any($1) and legal_hold)", cancellationToken, chain).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Held, 409);
        }

        var now = clock.UtcNow;
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Each version's change-log entry carries its own earlier status (S1.11c1 review finding 10, CR-051).
        var before = await Notifications.NotificationConsumer.ReadAsync(c, tx, "select id, status from doc.files where id = any($1) and status <> 'deleted' order by id for update",
            r => (Id: r.GetGuid(0), Status: r.GetString(1)), cancellationToken, chain).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            update doc.files set status = 'deleted', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = any($1) and status <> 'deleted'
            """, cancellationToken, before.Select(b => b.Id).ToArray(), now, actor.UserId).ConfigureAwait(false);
        foreach (var (id, status) in before)
        {
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            await Log(c, tx, row, "delete", [("status", status, FileStatuses.Deleted)], now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetLegalHoldAsync(Guid fileId, bool hold, string? reason, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(DocumentPermissions.LegalHold, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        if (hold && string.IsNullOrWhiteSpace(reason))
        {
            throw new DocumentException(DocumentErrors.Invalid);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // The right to hold is its own sensitive permission (legal and compliance staff need not read the record); no content is shown.
        var file = await FileRows.FindAsync(c, null, fileId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(DocumentErrors.NotFound, 404);
        if (_confidential.Contains(file.OwnerType) || !await caller.CoversCompanyAsync(DocumentPermissions.LegalHold, file.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.NotFound, 404);
        }

        var now = clock.UtcNow;
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var typed = hold ? HoldReasons.Typed(reason!) : null;
        if (typed is { Length: 0 })
        {
            throw new DocumentException(DocumentErrors.Invalid);
        }

        // The person's hold and the product's stand side by side: neither replaces nor releases the other (S1.97, R-3094). Every version is locked, so none changes between this look and the change.
        var versions = await Notifications.NotificationConsumer.ReadAsync(c, tx, "select id, legal_hold, legal_hold_reason from doc.files where id = any($1) order by id for update",
            r => (Id: r.GetGuid(0), Held: r.GetBoolean(1), Reason: r.IsDBNull(2) ? null : r.GetString(2)), cancellationToken,
            (await FileRows.ChainAsync(c, tx, fileId, cancellationToken).ConfigureAwait(false)).ToArray()).ConfigureAwait(false);
        var parts = versions.Where(v => v.Held).Select(v => HoldReasons.Parts(v.Reason)).ToList();
        if (!hold && parts.Exists(p => p.Product is not null) && parts.TrueForAll(p => p.Person is null))
        {
            throw new DocumentException(DocumentErrors.HeldByProduct, 409);
        }

        // Each version's change-log entry carries its own earlier hold and reason, and only what changed (S1.11c1 review finding 10, CR-051).
        foreach (var (id, held, oldReason) in versions)
        {
            var newReason = HoldReasons.Join(typed, held ? HoldReasons.Parts(oldReason).Product : null);
            var stays = newReason is not null;
            if (held == stays && string.Equals(oldReason, newReason, StringComparison.Ordinal))
            {
                continue;
            }

            await IdentityDb.ExecuteAsync(c, tx, """
                update doc.files set legal_hold = $2, legal_hold_reason = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                """, cancellationToken, id, stays, newReason, now, actor.UserId).ConfigureAwait(false);
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            var changes = new List<(string, object?, object?)>();
            if (held != stays)
            {
                changes.Add(("legal_hold", held, stays));
            }

            if (!string.Equals(oldReason, newReason, StringComparison.Ordinal))
            {
                changes.Add(("legal_hold_reason", oldReason, newReason));
            }

            await Log(c, tx, row, "update", changes, now, cancellationToken).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, hold ? DocumentEvents.LegalHoldSet : DocumentEvents.LegalHoldReleased, actor.UserId.ToString(), id.ToString(), Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["file_id"] = id.ToString(), ["reason"] = typed }, actor.UserId), cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetentionReviewItem>> RetentionReviewAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(DocumentPermissions.RetentionReview, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<RetentionReviewItem>();
        foreach (var files in (await Retention.DueAsync(c, "review", clock.UtcNow, cancellationToken).ConfigureAwait(false)).Where(d => !_confidential.Contains(d.File.OwnerType)).GroupBy(d => d.File.CompanyId))
        {
            if (await caller.CoversCompanyAsync(DocumentPermissions.RetentionReview, files.Key, cancellationToken).ConfigureAwait(false))
            {
                // The name of a file says what is kept about somebody: only files of records the caller may read are listed (R-3526).
                foreach (var d in files)
                {
                    if (await MayReadAsync(d.File, cancellationToken).ConfigureAwait(false))
                    {
                        items.Add(new RetentionReviewItem(d.File.Id, d.File.OwnerType, d.File.OwnerId, d.File.FileName, d.File.DocumentType!, d.DueOn, d.RuleOlder));
                    }
                }
            }
        }

        return items;
    }

    public async Task<IReadOnlyList<LegalHoldItem>> LegalHoldsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(DocumentPermissions.LegalHold, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Only holds set by hand: the product's own are released by the product, and no file of a record its reader must not know of is named (R-3094).
        var held = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            select {FileRows.Columns} from doc.files f
            where f.legal_hold and f.storage_key <> $1 and {FileRows.IsHead} and f.legal_hold_reason is not null and f.legal_hold_reason <> all($2) and f.legal_hold_reason !~ $3 and f.owner_type <> all($4)
            order by f.updated_at desc, f.id
            """, FileRows.Read, cancellationToken, FileStatuses.PurgedKey, HoldReasons.Fixed, HoldReasons.ModuleForm, _confidential.ToArray()).ConfigureAwait(false);
        var items = new List<LegalHoldItem>();
        foreach (var files in held.GroupBy(f => f.CompanyId))
        {
            if (await caller.CoversCompanyAsync(DocumentPermissions.LegalHold, files.Key, cancellationToken).ConfigureAwait(false))
            {
                items.AddRange(files.Select(f => new LegalHoldItem(f.Id, f.OwnerType, f.OwnerId, f.FileName, f.DocumentType, HoldReasons.Shown(f.LegalHoldReason)!)));
            }
        }

        return items;
    }

    public async Task<HoldableFiles> HoldableAsync(string name, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(DocumentPermissions.LegalHold, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        var text = (name ?? string.Empty).Trim();
        if (text.Length is < 3 or > 100)
        {
            throw new DocumentException(DocumentErrors.Invalid);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var companies = new List<Guid>();
        foreach (var company in await Notifications.NotificationConsumer.ReadAsync(c, null, "select id from org.companies", r => r.GetGuid(0), cancellationToken).ConfigureAwait(false))
        {
            if (await caller.CoversCompanyAsync(DocumentPermissions.LegalHold, company, cancellationToken).ConfigureAwait(false))
            {
                companies.Add(company);
            }
        }

        // position() instead of a pattern: what was typed is text, never a pattern.
        var found = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            select {FileRows.Columns} from doc.files f
            where f.company_id = any($1) and position(lower($2) in lower(f.file_name)) > 0 and f.status <> 'deleted' and f.storage_key <> $3 and f.owner_type <> all($4) and {FileRows.IsHead}
              and (not f.legal_hold or f.legal_hold_reason = any($6) or f.legal_hold_reason ~ $7)
            order by f.created_at desc, f.id limit $5
            """, FileRows.Read, cancellationToken, companies.ToArray(), text, FileStatuses.PurgedKey, _confidential.ToArray(), HoldableLookedAt + 1, HoldReasons.Fixed, HoldReasons.ModuleForm).ConfigureAwait(false);
        var items = new List<HoldableFile>();
        foreach (var file in found.Take(HoldableLookedAt))
        {
            if (await MayReadAsync(file, cancellationToken).ConfigureAwait(false))
            {
                if (items.Count == HoldableShown)
                {
                    return new HoldableFiles(items, true);
                }

                items.Add(new HoldableFile(file.Id, file.OwnerType, file.OwnerId, file.FileName, file.DocumentType));
            }
        }

        return new HoldableFiles(items, found.Count > HoldableLookedAt);
    }

    public async Task<BlockedFiles> BlockedAsync(CancellationToken cancellationToken)
    {
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var companies = new List<Guid>();
        foreach (var company in await Notifications.NotificationConsumer.ReadAsync(c, null, "select id from org.companies", r => r.GetGuid(0), cancellationToken).ConfigureAwait(false))
        {
            if (await caller.CoversCompanyAsync(DocumentPermissions.RetentionReview, company, cancellationToken).ConfigureAwait(false))
            {
                companies.Add(company);
            }
        }

        var me = actor.UserId;
        var found = await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            select {FileRows.Columns} from doc.files f
            where f.status = any($1) and (f.created_by = $2 or f.company_id = any($3))
            order by f.created_at desc, f.id limit $4
            """, FileRows.Read, cancellationToken, new[] { FileStatuses.Quarantined, FileStatuses.Infected }, me, companies.ToArray(), BlockedShown + 1).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var names = new Dictionary<Guid, string?>();
        var items = new List<BlockedFile>();
        foreach (var file in found.Take(BlockedShown).Select(Marked))
        {
            var mine = file.CreatedBy == me;
            var knows = mine || await MayReadAsync(file, cancellationToken).ConfigureAwait(false);
            var kept = _confidential.Contains(file.OwnerType);

            // Kind and sender together can tell something about the person: the sender of a sensitive or confidential paper is named to its readers only.
            var sender = knows || (!kept && !file.IsSensitive
                && await Access.PeopleReach.SeesAsync(c, null, caller, "iam.users.read", file.CreatedBy, me, today, cancellationToken).ConfigureAwait(false));
            if (sender && !names.ContainsKey(file.CreatedBy))
            {
                names[file.CreatedBy] = await IdentityDb.ScalarAsync<string?>(c, null, "select display_name from iam.users where id = $1", cancellationToken, file.CreatedBy).ConfigureAwait(false);
            }

            items.Add(new BlockedFile(file.Id, kept && !knows ? null : file.OwnerType, knows ? file.FileName : null, knows ? file.DocumentType : null, file.CreatedAt, file.ScannedAt, sender ? names[file.CreatedBy] : null, mine));
        }

        return new BlockedFiles(items, found.Count > BlockedShown);
    }

    /// <summary>Whether the caller may read the record of the file, and the file itself when it is sensitive. A refusal is an answer here, never an error: the file is left out.</summary>
    private async Task<bool> MayReadAsync(FileRow file, CancellationToken ct)
    {
        try
        {
            var access = await OwnerAccessAsync(file.OwnerType, file.OwnerId, ct, throwUnknown: false).ConfigureAwait(false);
            return access.CanRead && (!Marked(file).IsSensitive || access.CanReadSensitive);
        }
        catch (DocumentException)
        {
            return false;
        }
    }

    /// <summary>The file when it exists, is not deleted and its record may be read by the caller (sensitive files need the sensitive right); otherwise null.</summary>
    private async Task<FileRow?> ReadableAsync(NpgsqlConnection c, Guid fileId, CancellationToken ct)
    {
        var file = await FileRows.FindAsync(c, null, fileId, ct).ConfigureAwait(false);
        if (file is null || file.Status == FileStatuses.Deleted)
        {
            return null;
        }

        file = Marked(file);
        var access = await OwnerAccessAsync(file.OwnerType, file.OwnerId, ct, throwUnknown: false).ConfigureAwait(false);
        return access is { CanRead: true } && (!file.IsSensitive || access.CanReadSensitive) ? file : null;
    }

    /// <summary>Whether every file of the owner is sensitive (<see cref="ISensitiveFilesOwner"/>).</summary>
    private bool AlwaysSensitive(string ownerType) => owners.Any(o => o is ISensitiveFilesOwner { FilesAreSensitive: true } && string.Equals(o.OwnerType, ownerType, StringComparison.Ordinal));

    /// <summary>The file as it is judged and shown: one stored before its owner's files became sensitive counts as sensitive too, so nothing stored has to be rewritten (S1.84b, R-2295).</summary>
    private FileRow Marked(FileRow file) => !file.IsSensitive && AlwaysSensitive(file.OwnerType) ? file with { IsSensitive = true } : file;

    /// <summary>For an owner of two sides' papers, a change of a file is its author's alone (R-3756).</summary>
    private async Task RequireOwnAsync(NpgsqlConnection c, string ownerType, Guid fileId, CancellationToken ct)
    {
        if (!owners.Any(o => o is IOwnFileChangesOwner && string.Equals(o.OwnerType, ownerType, StringComparison.Ordinal)))
        {
            return;
        }

        var chain = (await FileRows.ChainAsync(c, null, fileId, ct).ConfigureAwait(false)).ToArray();
        Require(!await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.files where id = any($1) and created_by <> $2)", ct, chain, actor.UserId).ConfigureAwait(false),
            DocumentErrors.Forbidden, 403);
    }

    private async Task<AttachmentOwnerAccess> OwnerAccessAsync(string ownerType, Guid ownerId, CancellationToken ct, bool throwUnknown = true)
    {
        var owner = owners.FirstOrDefault(o => string.Equals(o.OwnerType, ownerType, StringComparison.Ordinal));
        if (owner is null)
        {
            return throwUnknown ? throw new DocumentException(DocumentErrors.UnknownOwner) : new AttachmentOwnerAccess(Guid.Empty, false, false, false);
        }

        // The owner's files are a gated function on phones (slice S1.61a, review M1): asked before the owner, so the refusal says why.
        if (owner is IDeviceGatedAttachmentOwner gated && deviceGate is not null && await gated.AsksAsync(ownerId, ct).ConfigureAwait(false)
            && await deviceGate.CheckAsync(gated.DeviceFunction, ct).ConfigureAwait(false) is { Allowed: false } refused)
        {
            throw new DocumentException(refused.ErrorKey!, 403);
        }

        return await owner.AccessAsync(ownerId, ct).ConfigureAwait(false) is { CanRead: true } found ? found : throw new DocumentException(DocumentErrors.NotFound, 404);
    }

    private async Task EnsureRoomAsync(NpgsqlConnection c, long adding, CancellationToken ct)
    {
        var limit = licence.Licence.Claims?.Limit(LimitKeys.StorageGb);
        if (limit is not { } gb)
        {
            return;
        }

        var used = Convert.ToInt64(await IdentityDb.ScalarAsync<object>(c, null, LimitSql.StorageBytes, ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (used + adding > gb * BytesPerGb)
        {
            throw new DocumentException(DocumentErrors.StorageFull, 409);
        }
    }

    private Task Log(NpgsqlConnection c, NpgsqlTransaction tx, FileRow file, string action, IReadOnlyList<(string Field, object? Before, object? After)> changes, DateTimeOffset now, CancellationToken ct) =>
        FileRows.LogAsync(c, tx, file, action, changes, actor.UserId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, ct);

    /// <summary>
    /// True when the insert lost the race for the newest version: the unique key <c>uq_files_previous_file_id</c> allows one
    /// live newer version per file (S1.11c1 review finding 5, CR-051).
    /// </summary>
    private static bool IsNewerVersionRace(PostgresException e) =>
        e.SqlState == PostgresErrorCodes.UniqueViolation && string.Equals(e.ConstraintName, "uq_files_previous_file_id", StringComparison.Ordinal);

    private static void Require(bool allowed, string error, int status)
    {
        if (!allowed)
        {
            throw new DocumentException(error, status);
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct) => (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
}
