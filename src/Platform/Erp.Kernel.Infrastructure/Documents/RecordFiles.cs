using System.Data.Common;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// The current files of a record (contract <see cref="IRecordFiles"/>, slice S1.32b): the head version of each attachment that is clean or still
/// waiting for its scan, not deleted and not archived. Read on the caller's transaction when one is given, otherwise on a connection of its own.
/// </summary>
public sealed class RecordFiles(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, IAuditContext audit) : IRecordFiles
{
    public async Task<IReadOnlyList<Guid>> CurrentAsync(string ownerType, Guid ownerId, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        const string Sql = $"""
            select f.id from doc.files f
            where f.owner_type = $1 and f.owner_id = $2 and f.status in ('clean', 'uploading') and f.archived_at is null and {FileRows.IsHead}
            order by f.created_at desc, f.id
            """;
        if (transaction is NpgsqlTransaction tx)
        {
            return await Notifications.NotificationConsumer.ReadAsync(tx.Connection!, tx, Sql, r => r.GetGuid(0), cancellationToken, ownerType, ownerId).ConfigureAwait(false);
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await Notifications.NotificationConsumer.ReadAsync(c, null, Sql, r => r.GetGuid(0), cancellationToken, ownerType, ownerId).ConfigureAwait(false);
    }

    public async Task<bool> AddedByOthersAsync(string ownerType, Guid ownerId, Guid userId, CancellationToken cancellationToken)
    {
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.files where owner_type = $1 and owner_id = $2 and status <> 'deleted' and created_by <> $3)",
            cancellationToken, ownerType, ownerId, userId).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecordFileInfo>> CurrentDetailsAsync(string ownerType, Guid ownerId, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        const string Sql = $"""
            select f.id, f.file_name, f.content_type, f.size_bytes, f.is_sensitive, f.status, f.created_at, f.document_type, f.created_by from doc.files f
            where f.owner_type = $1 and f.owner_id = $2 and f.status in ('clean', 'uploading', 'quarantined', 'infected') and f.archived_at is null and {FileRows.IsHead}
            order by f.created_at desc, f.id
            """;
        static RecordFileInfo Row(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetBoolean(4), r.GetString(5), r.GetFieldValue<DateTimeOffset>(6))
        {
            DocumentType = r.IsDBNull(7) ? null : r.GetString(7),
            UploadedBy = r.GetGuid(8),
        };
        if (transaction is NpgsqlTransaction tx)
        {
            return await Notifications.NotificationConsumer.ReadAsync(tx.Connection!, tx, Sql, Row, cancellationToken, ownerType, ownerId).ConfigureAwait(false);
        }

        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await Notifications.NotificationConsumer.ReadAsync(c, null, Sql, Row, cancellationToken, ownerType, ownerId).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> ChecksumsAsync(IReadOnlyCollection<Guid> fileIds, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        if (fileIds.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        const string Sql = "select f.id, f.checksum from doc.files f where f.id = any($1) and f.status in ('clean', 'uploading') and f.archived_at is null";
        var ids = fileIds.Distinct().ToArray();
        IReadOnlyList<(Guid Id, string Checksum)> rows;
        if (transaction is NpgsqlTransaction tx)
        {
            rows = await Notifications.NotificationConsumer.ReadAsync(tx.Connection!, tx, Sql, r => (r.GetGuid(0), r.GetString(1)), cancellationToken, ids).ConfigureAwait(false);
        }
        else
        {
            await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            rows = await Notifications.NotificationConsumer.ReadAsync(c, null, Sql, r => (r.GetGuid(0), r.GetString(1)), cancellationToken, ids).ConfigureAwait(false);
        }

        return rows.ToDictionary(r => r.Id, r => r.Checksum);
    }

    public async Task HoldAsync(IReadOnlyCollection<Guid> fileIds, string reason, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (fileIds.Count == 0)
        {
            return;
        }

        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection!;
        var chain = new HashSet<Guid>();
        foreach (var id in fileIds.Distinct())
        {
            chain.UnionWith(await FileRows.ChainAsync(c, tx, id, cancellationToken).ConfigureAwait(false));
        }

        var now = clock.UtcNow;
        var text = reason.Trim();
        var versions = await HoldsAsync(c, tx, chain, cancellationToken).ConfigureAwait(false);
        foreach (var (id, held, oldReason) in versions)
        {
            var (person, product) = held ? HoldReasons.Parts(oldReason) : (null, null);
            if (product is not null || (held && oldReason is null))
            {
                continue; // held by the product already: that reason stays
            }

            // Beside a hold a person set, so that the file stays protected when the person's is released (S1.97, R-3094).
            var newReason = HoldReasons.Join(person, text)!;
            await SetAsync(c, tx, id, true, newReason, now, cancellationToken).ConfigureAwait(false);
            await RecordAsync(c, tx, id, DocumentEvents.LegalHoldSet, text, held ? [("legal_hold_reason", oldReason, newReason)] : [("legal_hold", false, true), ("legal_hold_reason", null, newReason)], now, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReleaseHoldAsync(IReadOnlyCollection<Guid> fileIds, string reasonPrefix, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonPrefix);
        if (fileIds.Count == 0)
        {
            return;
        }

        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection!;
        var chain = new HashSet<Guid>();
        foreach (var id in fileIds.Distinct())
        {
            chain.UnionWith(await FileRows.ChainAsync(c, tx, id, cancellationToken).ConfigureAwait(false));
        }

        var now = clock.UtcNow;
        var prefix = reasonPrefix.Trim();
        foreach (var (id, held, oldReason) in await HoldsAsync(c, tx, chain, cancellationToken).ConfigureAwait(false))
        {
            var (person, product) = held ? HoldReasons.Parts(oldReason) : (null, null);
            if (product is null || !product.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            await SetAsync(c, tx, id, person is not null, person, now, cancellationToken).ConfigureAwait(false);
            await RecordAsync(c, tx, id, DocumentEvents.LegalHoldReleased, product, person is not null ? [("legal_hold_reason", oldReason, person)] : [("legal_hold", true, false), ("legal_hold_reason", oldReason, null)], now, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<Guid>> UntypedAsync(string ownerType, Guid? after, int most, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var tx = (NpgsqlTransaction)transaction;
        return await Notifications.NotificationConsumer.ReadAsync(tx.Connection!, tx, """
            select distinct f.owner_id from doc.files f where f.owner_type = $1 and f.document_type is null and f.storage_key <> $2 and f.owner_id > $3 order by f.owner_id limit $4
            """, r => r.GetGuid(0), cancellationToken, ownerType, FileStatuses.PurgedKey, after ?? Guid.Empty, most).ConfigureAwait(false);
    }

    public async Task<int> GiveTypesAsync(string ownerType, IReadOnlyDictionary<Guid, string> types, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(types);
        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection!;
        var now = clock.UtcNow;
        var given = 0;
        foreach (var (ownerId, type) in types)
        {
            foreach (var id in await Notifications.NotificationConsumer.ReadAsync(c, tx, """
                update doc.files set document_type = $3, type_given_at = $4, updated_at = $4, updated_by = $5, row_version = row_version + 1
                where owner_type = $1 and owner_id = $2 and document_type is null and storage_key <> $6 returning id
                """, r => r.GetGuid(0), cancellationToken, ownerType, ownerId, type, now, actor.UserId, FileStatuses.PurgedKey).ConfigureAwait(false))
            {
                var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
                await FileRows.LogAsync(c, tx, row, "update", [("document_type", null, type)], actor.UserId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, cancellationToken).ConfigureAwait(false);
                given++;
            }
        }

        return given;
    }

    private static Task<List<(Guid Id, bool Held, string? Reason)>> HoldsAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Notifications.NotificationConsumer.ReadAsync(c, tx, "select id, legal_hold, legal_hold_reason from doc.files where id = any($1) order by id for update",
            r => (r.GetGuid(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetString(2)), ct, ids.ToArray());

    private Task<int> SetAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, bool held, string? reason, DateTimeOffset now, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, """
            update doc.files set legal_hold = $2, legal_hold_reason = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
            """, ct, id, held, reason, now, actor.UserId);

    private async Task RecordAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string securityEvent, string reason, IReadOnlyList<(string, object?, object?)> changes, DateTimeOffset now, CancellationToken ct)
    {
        var row = (await FileRows.FindAsync(c, tx, id, ct).ConfigureAwait(false))!;
        await FileRows.LogAsync(c, tx, row, "update", changes, actor.UserId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, ct).ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, securityEvent, actor.UserId.ToString(), id.ToString(), Severities.Info,
            new System.Text.Json.Nodes.JsonObject { ["file_id"] = id.ToString(), ["reason"] = reason }, actor.UserId), ct).ConfigureAwait(false);
    }
}
