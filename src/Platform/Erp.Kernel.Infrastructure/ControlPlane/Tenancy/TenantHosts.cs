using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>Host names of a customer in the control plane (cp.tenant_domains).</summary>
public static class TenantHosts
{
    /// <summary>
    /// The primary host (or the first one) of a customer database by its runtime code: the production database's own hosts for a customer code, the copy's own
    /// hosts for <c>code-uat</c> or <c>code-sandbox</c> (slice S1.63b: links in a copy's e-mails point at the copy, production's never at a copy); null when unknown.
    /// </summary>
    public static async Task<string?> PrimaryAsync(ControlPlaneOptions options, string tenantCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (customer, environment) = Application.ControlPlane.Tenancy.EnvironmentCodes.Split(tenantCode);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select h.host from cp.tenant_domains h join cp.tenants t on t.id = h.tenant_id
            left join cp.tenant_databases d on d.id = h.tenant_database_id
            where t.code = $1 and (($2::text is null and h.tenant_database_id is null) or (d.env_type = $2 and d.status <> 'retired'))
              and coalesce(h.domain_state, 'active') = 'active' 
            order by h.is_primary desc, h.created_at, h.id limit 1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = customer });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)environment ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
