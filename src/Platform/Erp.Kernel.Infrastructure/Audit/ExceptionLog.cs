using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Contracts.Audit;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// The overridden rules of the customer (FR-XM-32; G7, B77, R-3766), read from the security events whose details say <c>kind = override</c>, the newest first. Read only; the events are the ones
/// written in the transaction of the decision, so the report never knows more or less than the decision itself.
/// </summary>
internal sealed class ExceptionLog(ITenantConnectionProvider tenant) : IExceptionLog
{
    public async Task<IReadOnlyList<ExceptionEntry>> ReadAsync(ExceptionLogQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var position = AuditQueryService.ParseCursor(query.After);
        await using var connection = await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select e.id, e.occurred_at, e.event_type, d.id, d.display_name, r.id, r.display_name, e.details -> 'payload' ->> 'reason', e.details -> 'payload'
            from aud.security_events e
            left join iam.users d on d.id::text = e.actor
            left join iam.users r on r.id::text = e.details -> 'payload' ->> 'requested_by'
            where e.details -> 'payload' ->> 'kind' = 'override'
              and ($1::text[] is null or e.event_type = any($1))
              and ($2::timestamptz is null or e.occurred_at >= $2)
              and ($3::timestamptz is null or e.occurred_at < $3)
              and ($4::timestamptz is null or (e.occurred_at, e.id) < ($4, $5))
            order by e.occurred_at desc, e.id desc
            limit $6
            """, (NpgsqlConnection)connection);
        void Add(NpgsqlDbType type, object? value) => command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = type, Value = value ?? DBNull.Value });
        Add(NpgsqlDbType.Array | NpgsqlDbType.Text, query.EventTypes?.ToArray());
        Add(NpgsqlDbType.TimestampTz, query.From?.ToUniversalTime());
        Add(NpgsqlDbType.TimestampTz, query.To?.ToUniversalTime());
        Add(NpgsqlDbType.TimestampTz, position?.At);
        Add(NpgsqlDbType.Uuid, position?.Id);
        Add(NpgsqlDbType.Integer, Math.Clamp(query.Limit, 1, AuditLimits.MaxPage + 1));
        var entries = new List<ExceptionEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var occurred = reader.GetFieldValue<DateTimeOffset>(1);
            using var details = JsonDocument.Parse(reader.GetString(8));
            entries.Add(new ExceptionEntry(id, occurred, reader.GetString(2), Id(3), Text(4), Id(5), Text(6), Text(7), details.RootElement.Clone(), AuditQueryService.Cursor(occurred, id)));
        }

        return entries;

        Guid? Id(int column) => reader.IsDBNull(column) ? null : reader.GetGuid(column);
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }
}

/// <summary>
/// The exception report of administrators and auditors (FR-XM-32; G7, B77, R-3766): every overridden rule of a period, in the plain words the module that wrote it gives (<see cref="IExceptionDescriber"/>).
/// The caller of <see cref="ReadAsync"/> has asked the right to read security events for all companies.
/// </summary>
internal sealed class ExceptionReport(IExceptionLog log, IEnumerable<IExceptionDescriber> describers) : IExceptionReport
{
    public async Task<AuditPage<ExceptionItem>> ReadAsync(DateTimeOffset? since, DateTimeOffset? until, string? cursor, int limit, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, AuditLimits.MaxPage);
        var entries = await log.ReadAsync(new ExceptionLogQuery(null, since, until, cursor, limit + 1), cancellationToken).ConfigureAwait(false);
        var page = entries.Take(limit).ToList();
        var words = new Dictionary<Guid, ExceptionAbout>();
        foreach (var describer in describers)
        {
            var own = page.Where(e => describer.EventTypes.Contains(e.EventType)).ToList();
            if (own.Count > 0)
            {
                foreach (var (id, about) in await describer.DescribeAsync(own, cancellationToken).ConfigureAwait(false))
                {
                    words[id] = about;
                }
            }
        }

        return new AuditPage<ExceptionItem>([.. page.Select(e => ExceptionItem.Of(e, words.GetValueOrDefault(e.Id)))], entries.Count > limit ? page[^1].Position : null);
    }
}
