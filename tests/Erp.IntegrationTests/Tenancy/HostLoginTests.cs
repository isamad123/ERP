using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// Review G31 L2 (R-3594): the logins are rebuilt exactly (<see cref="WorkerLoginTests"/> has the worker's). The lists stand in this test on purpose: a right added to <see cref="ControlPlaneAdmin"/> is written down a second time, by somebody who asked whether the host needs it.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-03")]
public sealed class HostLoginTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Api =
    [
        "audit_anchors SELECT(day,last_hash,tenant_id)",
        "db_clusters SELECT",
        "entitlements SELECT",
        "fleet_run_tenants SELECT",
        "fleet_runs SELECT",
        "licence_revocations SELECT",
        "masking_profiles SELECT",
        "pack_catalog SELECT",
        "platform_audit INSERT,SELECT",
        "platform_credentials DELETE,INSERT,SELECT,UPDATE",
        "platform_mfa_devices DELETE,INSERT,SELECT,UPDATE",
        "platform_requests INSERT,SELECT,UPDATE",
        "platform_saved_views DELETE,INSERT,SELECT,UPDATE",
        "platform_sessions INSERT,SELECT,UPDATE",
        "platform_tokens DELETE,INSERT,SELECT,UPDATE",
        "platform_users INSERT,SELECT,UPDATE",
        "push_relay_deliveries SELECT",
        "push_relay_installations SELECT",
        "push_relay_installations UPDATE(revoke_reason,revoked_at,revoked_by,row_version,updated_at,updated_by)",
        "push_relay_licences SELECT",
        "push_relay_licences UPDATE(block_reason,blocked_at,blocked_by,rate_per_day,rate_per_minute,row_version,status,updated_at,updated_by)",
        "push_relay_usage SELECT",
        "push_relay_windows INSERT,SELECT",
        "push_relay_windows UPDATE(closed_at,closed_by,row_version,updated_at,updated_by)",
        "signing_keys SELECT",
        "support_grants INSERT,SELECT,UPDATE",
        "tenant_databases SELECT",
        "tenant_domains SELECT",
        "tenant_module_versions SELECT",
        "tenant_moves SELECT",
        "tenant_offboardings SELECT",
        "tenant_offboardings UPDATE(copy_export_id,copy_manifest_sha256,copy_state,copy_stated_at,copy_stated_by,copy_stated_via,copy_statement,row_version,updated_at,updated_by)",
        "tenant_pack_versions SELECT",
        "tenants SELECT",
        "usage_meters SELECT",
    ];

    private static readonly string[] Console =
    [
        "audit_anchors SELECT",
        "db_clusters SELECT",
        "entitlements INSERT,SELECT,UPDATE",
        "fleet_run_tenants INSERT,SELECT,UPDATE",
        "fleet_runs INSERT,SELECT,UPDATE",
        "licence_revocations INSERT,SELECT",
        "license_events INSERT,SELECT",
        "masking_profiles INSERT,SELECT",
        "module_catalog SELECT",
        "pack_catalog SELECT",
        "platform_audit INSERT,SELECT",
        "platform_users SELECT",
        "signing_keys SELECT",
        "support_grants SELECT,UPDATE",
        "tenant_databases INSERT,SELECT,UPDATE",
        "tenant_domains DELETE,INSERT,SELECT,UPDATE",
        "tenant_module_versions INSERT,SELECT,UPDATE",
        "tenant_moves INSERT,SELECT,UPDATE",
        "tenant_offboardings INSERT,SELECT,UPDATE",
        "tenant_pack_versions DELETE,INSERT,SELECT,UPDATE",
        "tenants INSERT,SELECT,UPDATE",
        "usage_meters INSERT,SELECT,UPDATE",
    ];

    [Fact]
    public Task FR_KRN_TEN_03_G31_migrate_gives_cp_api_exactly_its_list() => RebuiltAsync(ControlPlaneAdmin.ApiRole, fx.ApiControlPlane, Api);

    [Fact]
    public Task FR_KRN_TEN_03_G31_migrate_gives_cp_console_exactly_its_list() => RebuiltAsync(ControlPlaneAdmin.ConsoleRole, fx.ConsoleControlPlane, Console);

    private async Task RebuiltAsync(string role, string login, string[] expected)
    {
        await using var owner = await fx.OpenControlPlaneAsync(Ct);
        foreach (var right in new[] { "delete on cp.entitlements", "insert on cp.signing_keys", "update (host) on cp.db_clusters", "select (checksum) on cp.schema_history", "truncate on cp.tenants" })
        {
            await TenancyFixture.ExecAsync(owner, $"grant {right} to {role}", Ct); // not on the list
        }

        for (var run = 0; run < 2; run++)
        {
            await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).BootstrapAsync(fx.Migrations, fx.Admin.Email, "Platform Admin", Ct);
        }

        // What the login can really do, however it came by it (its role, PUBLIC or another role): whole tables, then single columns beyond them.
        await using var host = new NpgsqlConnection(login);
        await host.OpenAsync(Ct);
        var rights = new List<string>();
        await using (var command = new NpgsqlCommand("""
            with t as (select c.oid, c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'cp' and c.relkind in ('r', 'p', 'v', 'm')),
            whole as (select t.oid, t.relname, p.priv from t cross join unnest(array['DELETE', 'INSERT', 'REFERENCES', 'SELECT', 'TRIGGER', 'TRUNCATE', 'UPDATE']) p(priv) where has_table_privilege(t.oid, p.priv)),
            columns as (
                select t.relname, p.priv, string_agg(a.attname, ',' order by a.attname) as names
                from t join pg_attribute a on a.attrelid = t.oid and a.attnum > 0 and not a.attisdropped cross join unnest(array['INSERT', 'REFERENCES', 'SELECT', 'UPDATE']) p(priv)
                where has_column_privilege(t.oid, a.attnum, p.priv) and not exists (select 1 from whole w where w.oid = t.oid and w.priv = p.priv)
                group by t.relname, p.priv)
            select line from (
                select relname || ' ' || string_agg(priv, ',' order by priv) as line from whole group by relname
                union all select relname || ' ' || priv || '(' || names || ')' from columns) l order by line collate "C"
            """, host))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rights.Add(reader.GetString(0));
            }
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), rights);
        Assert.Equal(0, await TenancyFixture.CountAsync(host, "select count(*) from pg_roles where rolname = current_user and (rolsuper or rolcreaterole or rolcreatedb or rolbypassrls)", Ct));
    }
}
