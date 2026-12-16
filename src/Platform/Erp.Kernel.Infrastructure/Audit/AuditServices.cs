using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// The access log (FR-KRN-AUD-02, GHR-02, HRM-PRV-05; ruling Q6): one row per answer that showed sensitive fields
/// unmasked, written on its own before the answer is returned. If it cannot be written the request fails.
/// Name rule (R-533, R-600): a list (no single record) viewed on screen that showed only fields naming the person (data-design key
/// <c>names</c>) is recorded once per user, table and day (UTC): the first such list writes the row, later ones that day add
/// nothing. A single record, an export, a print and any answer that also showed another classed field are recorded every time.
/// </summary>
public sealed class SensitiveAccessLog(ITenantConnectionProvider tenant, IClock clock, IAuditContext audit, ResourceCatalog? resources = null) : ISensitiveAccessLog
{
    public async Task RecordAsync(string resource, Guid? entityId, IReadOnlyList<string> fields, string action, int rowCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
        {
            return;
        }

        var actor = audit.ActorUserId ?? BaselineSeed.SystemUserId;
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (IsNameList(resources, resource, entityId, fields, action))
        {
            await AuditDb.AppendNameListAccessAsync(connection, actor, resource, fields, rowCount, audit.CorrelationId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return;
        }

        await AuditDb.AppendAccessAsync(connection, actor, resource, entityId, fields, action, rowCount, audit.CorrelationId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The row with the viewer's purpose and the scope of the view (slice S1.64c, R-976): written every time, never folded into a name list.</summary>
    public async Task RecordAsync(string resource, Guid? entityId, IReadOnlyList<string> fields, string action, int rowCount, string? purpose, string? viewScope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
        {
            return;
        }

        var actor = audit.ActorUserId ?? BaselineSeed.SystemUserId;
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AuditDb.AppendAccessWithPurposeAsync(connection, actor, resource, entityId, fields, action, rowCount, audit.CorrelationId, clock.UtcNow, purpose, viewScope, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>True for a list viewed on screen whose shown classed fields all name the person (R-600).</summary>
    public static bool IsNameList(ResourceCatalog? resources, string resource, Guid? entityId, IReadOnlyList<string> fields, string action)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (entityId is not null || action != "view" || fields.Count == 0 || resources?.Find(resource) is not { } table)
        {
            return false;
        }

        return fields.All(f => table.Fields.Find(f) is { IsName: true });
    }
}

/// <summary>The audit context of a process that is not serving a request (migrator, operator commands): the system acts.</summary>
public sealed class SystemAuditContext : IAuditContext
{
    public Guid CorrelationId { get; } = Guid.CreateVersion7();

    public string? IpAddress => null;

    public string Source => AuditSources.System;

    public Guid? ActorUserId => null;

    public string ActorKind => ActorKinds.System;
}

/// <summary>
/// Destroys a data subject's audit key (spec 03 R-21; the kernel operation that retention and erasure use later,
/// HRM-PRV-04, ADM-SEC-06). Afterwards that person's personal values in the change log read as erased; the chain still
/// verifies. Recorded as a critical security event in the same transaction.
/// </summary>
public sealed class SubjectKeyService(ITenantConnectionProvider tenant, IClock clock, IAuditContext audit)
{
    public const string EventType = "aud.subject_key_destroyed";

    /// <summary>The ones of <paramref name="personIds"/> whose key exists and has not been destroyed.</summary>
    public async Task<IReadOnlyList<Guid>> LiveAsync(IReadOnlyCollection<Guid> personIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(personIds);
        if (personIds.Count == 0)
        {
            return [];
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select person_id from aud.subject_keys where person_id = any($1) and destroyed_at is null", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = personIds.ToArray() });
        var live = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            live.Add(reader.GetGuid(0));
        }

        return live;
    }

    public async Task<bool> DestroyAsync(Guid personId, string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var now = clock.UtcNow;
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select aud.destroy_subject_key($1, $2)", connection, tx);
        command.Parameters.Add(new NpgsqlParameter { Value = personId });
        command.Parameters.Add(new NpgsqlParameter { Value = now });
        var destroyed = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (destroyed)
        {
            var details = new System.Text.Json.Nodes.JsonObject { ["person_id"] = personId, ["reason"] = reason, ["correlation_id"] = audit.CorrelationId };
            await AuditDb.AppendSecurityEventAsync(connection, tx, new SecurityEventRecord(now, EventType, audit.ActorUserId?.ToString(), "person:" + personId, Severities.Critical, details, audit.ActorUserId ?? BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return destroyed;
    }
}

/// <summary>The kernel contract <see cref="Erp.Kernel.Contracts.Privacy.ISubjectAuditKeys"/> over <see cref="SubjectKeyService"/> (slice S1.66c).</summary>
public sealed class SubjectAuditKeys(SubjectKeyService keys) : Erp.Kernel.Contracts.Privacy.ISubjectAuditKeys
{
    public Task<bool> DestroyAsync(Guid subjectId, string reason, CancellationToken cancellationToken) => keys.DestroyAsync(subjectId, reason, cancellationToken);

    public Task<IReadOnlyList<Guid>> LiveAsync(IReadOnlyCollection<Guid> subjectIds, CancellationToken cancellationToken) => keys.LiveAsync(subjectIds, cancellationToken);
}

/// <summary>The kernel contract <see cref="Erp.Kernel.Contracts.Privacy.IOutboundErasure"/> over the customer's outbound queue (slice S1.66c, review M1).</summary>
public sealed class OutboundErasure(ITenantConnectionProvider tenant, IClock clock) : Erp.Kernel.Contracts.Privacy.IOutboundErasure
{
    public async Task<int> EraseRecipientsAsync(IReadOnlyCollection<string> addresses, string replacement, CancellationToken cancellationToken, string? eventPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacement);
        var lower = addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (lower.Length == 0)
        {
            return 0;
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("update ntf.outbound_messages set recipient = $2, secret = null, updated_at = $3, row_version = row_version + 1 where lower(recipient) = any($1) and ($4::text is null or (event_code is null or starts_with(event_code, $4)))", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = lower });
        command.Parameters.Add(new NpgsqlParameter { Value = replacement });
        command.Parameters.Add(new NpgsqlParameter { Value = clock.UtcNow });
        command.Parameters.Add(new NpgsqlParameter<string?> { TypedValue = eventPrefix, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The kernel contract <see cref="Erp.Kernel.Contracts.Privacy.IOutboundMessageLog"/> over the customer's outbound queue (slice S1.66d, review S1.66c M1).</summary>
public sealed class OutboundMessageLog(ITenantConnectionProvider tenant) : Erp.Kernel.Contracts.Privacy.IOutboundMessageLog
{
    public async Task<IReadOnlyList<Erp.Kernel.Contracts.Privacy.OutboundMessageSummary>> ForRecipientsAsync(IReadOnlyCollection<string> addresses, int limit, CancellationToken cancellationToken, string? eventPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var lower = addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (lower.Length == 0)
        {
            return [];
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select event_code, channel, status, created_at from ntf.outbound_messages where lower(recipient) = any($1) and ($3::text is null or (event_code is null or starts_with(event_code, $3))) order by created_at desc limit $2", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = lower });
        command.Parameters.Add(new NpgsqlParameter { Value = Math.Clamp(limit, 1, 1000) });
        command.Parameters.Add(new NpgsqlParameter<string?> { TypedValue = eventPrefix, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        var rows = new List<Erp.Kernel.Contracts.Privacy.OutboundMessageSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3)));
        }

        return rows;
    }
}
