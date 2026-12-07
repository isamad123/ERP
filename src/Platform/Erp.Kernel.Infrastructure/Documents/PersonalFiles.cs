using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Files of a person's records for the privacy tools (contract <see cref="IPersonalFiles"/>, slice S1.53a, CR-129 detail a; GHR-05, FR-HRM-PRV-04, KRN-DOC-04).
/// A file is held when any version of its attachment is under legal hold (S1.11c1 review finding 2); destroying works like the retention job's delete: the row
/// stays, marked deleted with the purged storage key, its change-log entry is written in the same transaction, and the content is removed from the store only
/// after that commit (a content that cannot be removed stays encrypted and unreferenced, and is logged).
/// </summary>
public sealed class PersonalFiles(ITenantConnectionProvider tenant, IClock clock, IAuditContext audit, IFileStore store, ILogger<PersonalFiles> log) : IPersonalFiles
{
    private static readonly Action<ILogger, Guid, string, Exception?> ContentLeft = LoggerMessage.Define<Guid, string>(LogLevel.Warning, new EventId(5301, "PrivacyFileContentLeft"),
        "Content of file {FileId} could not be removed from the store ({Error}); it stays encrypted and unreferenced");

    public async Task<IReadOnlyList<PersonalFile>> ListAsync(IReadOnlyCollection<Guid> ownerIds, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownerIds);
        ArgumentNullException.ThrowIfNull(fileIds);
        if (ownerIds.Count == 0 && fileIds.Count == 0)
        {
            return [];
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await Notifications.NotificationConsumer.ReadAsync(c, null, $"""
            {FileRows.HeldChains},
            named as (
                select id from doc.files where owner_id = any($1) or id = any($2)
                union select n.id from doc.files n join doc.files p on n.previous_file_id = p.id where p.id = any($2))
            select f.id, f.owner_type, f.owner_id, f.file_name, f.document_type, f.size_bytes,
                   f.legal_hold or f.id in (select id from held_up union select id from held_down) as held, f.created_at
            from doc.files f
            where f.id in (select id from named) and f.status <> 'deleted' and f.storage_key <> $3
            order by f.created_at, f.id
            """, r => new PersonalFile(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5), r.GetBoolean(6),
                r.GetFieldValue<DateTimeOffset>(7)), cancellationToken, ownerIds.ToArray(), fileIds.ToArray(), FileStatuses.PurgedKey).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Guid>> DestroyAsync(IReadOnlyCollection<Guid> fileIds, string reason, Guid actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var ct = cancellationToken;
        var destroyed = new List<Guid>();
        if (fileIds.Count == 0)
        {
            return destroyed;
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var chains = new HashSet<Guid>();
        foreach (var id in fileIds.Distinct())
        {
            if (chains.Contains(id))
            {
                continue;
            }

            var chain = await FileRows.ChainAsync(c, null, id, ct).ConfigureAwait(false);
            chains.UnionWith(chain);
            if ((await FileRows.ChainHoldAsync(c, null, id, ct).ConfigureAwait(false)).Held)
            {
                continue; // a legal hold stops it (KRN-DOC-04): the whole attachment stays
            }

            foreach (var versionId in chain)
            {
                var removedKey = await DestroyOneAsync(c, versionId, reason, actorId, ct).ConfigureAwait(false);
                if (removedKey is null)
                {
                    continue;
                }

                destroyed.Add(versionId);
                try
                {
                    await store.DeleteAsync(removedKey, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    ContentLeft(log, versionId, e.GetType().Name, null);
                }
            }
        }

        return destroyed;
    }

    /// <summary>Marks one version destroyed in its own transaction (again checking the hold); answers the storage key whose content is now to be removed.</summary>
    private async Task<string?> DestroyOneAsync(NpgsqlConnection c, Guid id, string reason, Guid actorId, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var file = await FileRows.FindAsync(c, tx, id, ct).ConfigureAwait(false);
        if (file is null || file.StorageKey == FileStatuses.PurgedKey || file.LegalHold)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return null;
        }

        var now = clock.UtcNow;
        var changed = await IdentityDb.ExecuteAsync(c, tx,
            "update doc.files set status = 'deleted', storage_key = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1 and not legal_hold and storage_key <> $2",
            ct, id, FileStatuses.PurgedKey, now, actorId).ConfigureAwait(false);
        if (changed != 1)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return null;
        }

        await FileRows.LogAsync(c, tx, file, "delete",
            [("status", file.Status, FileStatuses.Deleted), ("content", "stored", "destroyed"), ("reason", null, reason.Length > 500 ? reason[..500] : reason)],
            actorId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return file.StorageKey;
    }
}
