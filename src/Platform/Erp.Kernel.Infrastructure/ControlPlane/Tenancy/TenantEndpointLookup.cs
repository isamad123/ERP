using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>
/// Reads the registry for the public lookup (slice S1.65b Build item 6). One query per well-formed code, the same query whatever the customer's state: the row is
/// read for active and suspended customers alike and the decision is made here (<see cref="TenantEndpointRules.Answer"/>), so an unknown and a suspended code
/// cost the same work. Only the production database's primary host is ever given (a UAT or sandbox copy is reached by its own host from QR or managed
/// configuration, R-851). No customer database is touched.
/// </summary>
public sealed class TenantEndpointLookup(ControlPlaneOptions options) : ITenantEndpointLookup
{
    private const string Sql = """
        select t.status, d.status,
               (select h.host from cp.tenant_domains h
                 where h.tenant_id = t.id and h.is_primary and h.tenant_database_id is null
                 order by h.host limit 1)
          from cp.tenants t
          left join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production' and d.status <> 'retired'
         where t.code = $1
         limit 1
        """;

    public async Task<string?> HostOfAsync(string? code, CancellationToken cancellationToken)
    {
        var normalized = TenantEndpointRules.Normalize(code);
        if (normalized is null)
        {
            return null; // a shape no customer code can have (the shape is public; nothing is read)
        }

        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(Sql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = normalized });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return TenantEndpointRules.Answer(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }
}
