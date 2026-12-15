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
        var held = await Notifications.NotificationConsumer.ReadAsync(c, tx, "select id from doc.files where id = any($1) and not legal_hold order by id for update",
            r => r.GetGuid(0), cancellationToken, chain.ToArray()).ConfigureAwait(false);
        if (held.Count == 0)
        {
            return;
        }

        var text = reason.Trim();
        await IdentityDb.ExecuteAsync(c, tx, """
            update doc.files set legal_hold = true, legal_hold_reason = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = any($1)
            """, cancellationToken, held.ToArray(), text, now, actor.UserId).ConfigureAwait(false);
        foreach (var id in held)
        {
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            await FileRows.LogAsync(c, tx, row, "update", [("legal_hold", false, true), ("legal_hold_reason", null, text)], actor.UserId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, cancellationToken).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, DocumentEvents.LegalHoldSet, actor.UserId.ToString(), id.ToString(), Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["file_id"] = id.ToString(), ["reason"] = text }, actor.UserId), cancellationToken).ConfigureAwait(false);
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
        var held = await Notifications.NotificationConsumer.ReadAsync(c, tx, """
            select id, legal_hold_reason from doc.files where id = any($1) and legal_hold and left(legal_hold_reason, length($2)) = $2 order by id for update
            """, r => (Id: r.GetGuid(0), Reason: r.IsDBNull(1) ? null : r.GetString(1)), cancellationToken, chain.ToArray(), prefix).ConfigureAwait(false);
        if (held.Count == 0)
        {
            return;
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            update doc.files set legal_hold = false, legal_hold_reason = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = any($1)
            """, cancellationToken, held.Select(h => h.Id).ToArray(), now, actor.UserId).ConfigureAwait(false);
        foreach (var (id, reason) in held)
        {
            var row = (await FileRows.FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false))!;
            await FileRows.LogAsync(c, tx, row, "update", [("legal_hold", true, false), ("legal_hold_reason", reason, null)], actor.UserId, audit.ActorKind, audit.Source, audit.CorrelationId, audit.IpAddress, now, cancellationToken).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, DocumentEvents.LegalHoldReleased, actor.UserId.ToString(), id.ToString(), Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["file_id"] = id.ToString(), ["reason"] = reason }, actor.UserId), cancellationToken).ConfigureAwait(false);
        }
    }
}
