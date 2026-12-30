using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>
/// The customer databases background work serves: active or suspended, with a database that is ready or being migrated; since S1.63b also each UAT or
/// sandbox copy once it is masked and until it expires, under its own runtime code (<c>code-uat</c>, R-751).
/// </summary>
public static class ServedTenants
{
    public static async Task<List<ResolvedTenant>> ListAsync(ControlPlaneOptions controlPlane, string? only, CancellationToken ct)
    {
        var list = new List<ResolvedTenant>();
        await using var cp = new NpgsqlConnection(controlPlane.ConnectionString);
        await cp.OpenAsync(ct).ConfigureAwait(false);
        var codes = new List<string>();
        await using (var command = Sql.Command(cp, null, """
            select x.code from (
                select case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end as code
                from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id
                where t.status in ('active', 'suspended', 'offboarding') and d.status in ('ready', 'migrating')
                  and (d.env_type = 'production' or (d.masked_at is not null and (d.expires_at is null or d.expires_at > now())))) x
            where ($1::text is null or x.code = $1)
            order by x.code
            """, [only]))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                codes.Add(reader.GetString(0));
            }
        }

        foreach (var code in codes)
        {
            if (await TenantDirectory.FindByCodeAsync(cp, code, ct).ConfigureAwait(false) is { } tenant)
            {
                list.Add(tenant);
            }
        }

        return list;
    }
}
