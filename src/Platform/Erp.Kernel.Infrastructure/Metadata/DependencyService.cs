using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.Entitlements;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>
/// What uses a set-up object, shown before it is changed or retired (S1.74d2; FR-ADM-NAV-06, R-2192). Every module says where it uses which objects (<see cref="IDependencySource"/>); this service asks them all. It only
/// informs: whether something in use may be retired is decided where it is retired. A use the person may not read is counted without its name, so that nobody retires something believing that nothing uses it.
/// </summary>
public sealed class DependencyService(ITenantConnectionProvider tenant, IPermissionChecker permissions, ICallerAccess access, IClock clock, IEnumerable<IDependencySource> sources) : IDependencies
{
    /// <summary>More uses than this are not told apart by company; the number is right all the same.</summary>
    private const int MostRows = 500;

    public async Task<IReadOnlyList<DependencyUse>?> UsesAsync(string kind, Guid id, CancellationToken cancellationToken)
    {
        var target = sources.SelectMany(s => s.Targets).FirstOrDefault(t => t.Kind == kind);
        if (target is null || !await permissions.HasPermissionAsync(target.ReadPermission, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        (string Code, string? Table, Guid? Company)? found = null;
        await using (var command = new NpgsqlCommand(target.Sql, connection) { Parameters = { new NpgsqlParameter<Guid> { TypedValue = id } } })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                found = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2));
            }
        }

        if (found is not { } o || (o.Company is not null && !await access.CoversCompanyAsync(target.ReadPermission, o.Company, cancellationToken).ConfigureAwait(false)))
        {
            return null;
        }

        // The customer's own day, not the UTC one (re-check of S1.74d2, N1), as in the report of missing rates: the number covers all companies.
        var now = clock.UtcNow;
        var zone = await CustomerLicence.TimeZoneAsync(connection, null, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        var today = LicenceStates.Today(now, LicenceStates.Zone(zone));
        var uses = new List<DependencyUse>();
        if (kind == DependencyKinds.CustomField && o.Table is { } table && await RecordsAsync(connection, table, o.Code, cancellationToken).ConfigureAwait(false) is var records and > 0)
        {
            uses.Add(new DependencyUse("record", records, []));
        }

        foreach (var query in sources.SelectMany(s => s.Queries).Where(q => q.Target == kind))
        {
            var (count, rows) = await RowsAsync(connection, query.Sql, id, o.Code, o.Table, today, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                continue;
            }

            var names = new List<IReadOnlyDictionary<string, string>>();
            if (await permissions.HasPermissionAsync(query.ReadPermission, cancellationToken).ConfigureAwait(false))
            {
                foreach (var (name, company) in rows)
                {
                    if (name is not null && names.Count < DependencyUse.MostNames
                        && (company is null || await access.CoversCompanyAsync(query.ReadPermission, company, cancellationToken).ConfigureAwait(false)))
                    {
                        names.Add(name);
                    }
                }
            }

            uses.Add(new DependencyUse(query.UsedBy, count, names));
        }

        return uses;
    }

    private static async Task<(long Count, List<(Dictionary<string, string>? Name, Guid? Company)> Rows)> RowsAsync(NpgsqlConnection c, string sql, Guid id, string code, string? table, DateOnly today, CancellationToken ct)
    {
        // The text is a constant of a module (IDependencySource); what a person sent is only ever a parameter.
        await using var command = new NpgsqlCommand($"select u.name::text, u.company, count(*) over () from ({sql}) u(name, company) order by 1 nulls last limit {MostRows}", c)
        {
            Parameters =
            {
                new NpgsqlParameter<Guid> { TypedValue = id },
                new NpgsqlParameter<string> { TypedValue = code },
                new NpgsqlParameter { Value = (object?)table ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text },
                new NpgsqlParameter<DateOnly> { TypedValue = today },
            },
        };
        var (count, rows) = (0L, new List<(Dictionary<string, string>?, Guid?)>());
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            count = reader.GetInt64(2);
            rows.Add((reader.IsDBNull(0) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(0)), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        }

        return (count, rows);
    }

    /// <summary>How many records hold a value of the custom field. The table's name comes from the database's own catalogue, quoted by it.</summary>
    private static async Task<long> RecordsAsync(NpgsqlConnection c, string table, string field, CancellationToken ct)
    {
        string? quoted;
        await using (var command = new NpgsqlCommand("""
            select format('%I.%I', n.nspname, r.relname) from pg_class r join pg_namespace n on n.oid = r.relnamespace
            join pg_attribute a on a.attrelid = r.oid and a.attname = 'custom' and a.atttypid = 'jsonb'::regtype and not a.attisdropped
            where r.relkind in ('r', 'p') and n.nspname || '.' || r.relname = $1
            """, c) { Parameters = { new NpgsqlParameter<string> { TypedValue = table } } })
        {
            quoted = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }

        if (quoted is null)
        {
            return 0;
        }

#pragma warning disable CA2100 // the name is quoted by the database from its own catalogue
        await using var count = new NpgsqlCommand($"select count(*) from {quoted} where custom ? $1 and custom -> $1 <> 'null'::jsonb", c) { Parameters = { new NpgsqlParameter<string> { TypedValue = field } } };
#pragma warning restore CA2100
        return (long)(await count.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }
}
