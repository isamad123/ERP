using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// R-578 (review S1.53b finding 8; slice file docs/slices/R-578-narrow-worker-login.md): the worker host's control-plane login is a member of
/// <see cref="ControlPlaneAdmin.WorkerRole"/> only. Every job test already runs the worker on it (<see cref="JobRig"/>); these tests name the
/// control-plane work of the worker one by one and prove that what the owner login could do and the worker never needs is refused.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WorkerLoginTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "R-578")]
    public async Task R578_NFR_05_the_worker_runs_its_control_plane_jobs_with_the_cp_worker_login()
    {
        var rig = await JobRig.StartAsync(fx, "wl", Ct);
        await using var _ = rig;
        try
        {
            // The rig builds the worker exactly as the host does, with the narrow login (not the owner's).
            var options = rig.Provider().GetRequiredService<ControlPlaneOptions>();
            Assert.Equal(fx.WorkerLogin, new NpgsqlConnectionStringBuilder(options.ConnectionString).Username);
            await using (var worker = new NpgsqlConnection(fx.WorkerControlPlane))
            {
                await worker.OpenAsync(Ct);
                Assert.Equal(0, await TenancyFixture.CountAsync(worker, "select count(*) from pg_roles where rolname = current_user and (rolsuper or rolcreaterole or rolbypassrls)", Ct));
                Assert.Equal(0, await TenancyFixture.CountAsync(worker, "select count(*) from pg_namespace where nspname = 'cp' and pg_has_role(current_user, nspowner, 'MEMBER')", Ct));
            }

            // Licence refresh: the state change (entitlement state, licence event), the usage readings (insert, then update of the month's row).
            await fx.SetDaysAfterEndAsync(rig.Code, 20, Ct);
            var refresh = await RunAsync(rig, KernelJobs.LicenceRefresh);
            Assert.True(await rig.StatusAsync(refresh, Ct) == "succeeded", await rig.DumpAsync(Ct));
            Assert.True(await rig.StatusAsync(await RunAsync(rig, KernelJobs.LicenceRefresh), Ct) == "succeeded", await rig.DumpAsync(Ct));
            await using var cp = await fx.OpenControlPlaneAsync(Ct);
            Assert.Equal("read_only", await TenancyFixture.ScalarTextAsync(cp, "select e.status from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.status <> 'superseded'", Ct, rig.Code));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.license_events l join cp.tenants t on t.id = l.tenant_id where t.code = $1 and l.event_type = 'state.changed'", Ct, rig.Code));
            Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.usage_meters u join cp.tenants t on t.id = u.tenant_id where t.code = $1 and u.row_version > 1", Ct, rig.Code) > 0);
            await fx.SetDaysAfterEndAsync(rig.Code, null, Ct);

            // Audit anchors: a finished day is copied to the control plane as the configured platform user, then checked against the copy.
            var company = await rig.ScalarAsync<Guid>("select id from org.companies order by created_at limit 1", Ct);
            await rig.QueueAsync("test.write", new { company_id = company, code = "WL1" }, ct: Ct);
            await rig.RunUntilIdleAsync(rig.Worker(), Ct);
            rig.Clock.Advance(TimeSpan.FromDays(2)); // a day is copied only a full day after it ended (AnchorPublisher)
            var publish = await RunAsync(rig, KernelJobs.AuditAnchorsPublish);
            Assert.True(await rig.StatusAsync(publish, Ct) == "succeeded", await rig.DumpAsync(Ct));
            Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.audit_anchors a join cp.tenants t on t.id = a.tenant_id where t.code = $1", Ct, rig.Code) >= 1);
            Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit a join cp.tenants t on t.id = a.tenant_id where t.code = $1 and a.action = 'audit.anchors_publish'", Ct, rig.Code) >= 1);
            rig.Clock.Advance(TimeSpan.FromDays(-1)); // the nightly check takes the previous day: the copied one
            var verify = await RunAsync(rig, KernelJobs.AuditVerify);
            Assert.True(await rig.StatusAsync(verify, Ct) == "succeeded", await rig.DumpAsync(Ct));
            Assert.Contains(await rig.LogsAsync(verify, Ct), l => l.Contains("control-plane copies compared: yes", StringComparison.Ordinal));

            // The e-mail sender's link host comes from the control plane too.
            Assert.Equal(TenancyFixture.HostOf(rig.Code), await TenantHosts.PrimaryAsync(fx.WorkerOptions, rig.Code, Ct));
        }
        finally
        {
            await fx.SetDaysAfterEndAsync(rig.Code, null, CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Requirement", "R-578")]
    public async Task R578_NFR_09_the_cp_worker_login_cannot_change_customers_licences_keys_or_the_audit_record()
    {
        await using var worker = new NpgsqlConnection(fx.WorkerControlPlane);
        await worker.OpenAsync(Ct);
        var refused = new (string Sql, object[] Values)[]
        {
            // Customers, databases, servers, keys, modules: read only.
            ("update cp.tenants set status = 'suspended' where code = $1", new object[] { fx.CodeA }),
            ("update cp.tenant_domains set host = host where false", []),
            ("update cp.tenant_databases set status = status where false", []),
            ("update cp.db_clusters set host = host where false", []),
            ("insert into cp.signing_keys (id, key_id, purpose, public_key, valid_from, created_at, created_by, updated_at, updated_by) select id, key_id || 'x', purpose, public_key, valid_from, created_at, created_by, updated_at, updated_by from cp.signing_keys limit 1", []),
            ("update cp.tenant_module_versions set installed_version = installed_version where false", []),
            // A licence: only its state moves; never its claims, dates or signature, never a new one, never removed.
            ("update cp.entitlements set claims = claims where false", []),
            ("update cp.entitlements set expires_at = expires_at where false", []),
            ("update cp.entitlements set signature = signature where false", []),
            ("insert into cp.entitlements select * from cp.entitlements where false", []),
            ("delete from cp.entitlements where false", []),
            // The record: added to, never rewritten or removed.
            ("delete from cp.audit_anchors where false", []),
            ("update cp.audit_anchors set last_hash = last_hash where false", []),
            ("delete from cp.license_events where false", []),
            ("delete from cp.usage_meters where false", []),
            ("update cp.usage_meters set tenant_id = tenant_id where false", []),
            ("delete from cp.platform_audit where false", []),
            ("select count(*) from cp.platform_audit", []),
            // Platform people and their sign-in: only the columns naming the acting user.
            ("select display_name from cp.platform_users limit 1", []),
            ("update cp.platform_users set role = role where false", []),
            ("select count(*) from cp.platform_credentials", []),
            ("select count(*) from cp.platform_sessions", []),
            ("select count(*) from cp.platform_mfa_devices", []),
            ("select count(*) from cp.platform_tokens", []),
            ("select count(*) from cp.platform_requests", []),
            // Everything else of the control plane, and the schema itself.
            ("select count(*) from cp.schema_history", []),
            ("select count(*) from cp.pack_catalog", []),
            ("select count(*) from cp.module_catalog", []),
            ("truncate cp.usage_meters", []),
            ("create table cp.r578_probe (id int)", []),
            ("alter table cp.tenants add column r578_probe int", []),
        };
        foreach (var (sql, values) in refused)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => TenancyFixture.ExecAsync(worker, sql, Ct, values));
            Assert.True(error.SqlState == PostgresErrorCodes.InsufficientPrivilege, sql + ": " + error.SqlState + " " + error.MessageText);
        }

        var role = await Assert.ThrowsAsync<PostgresException>(() => TenancyFixture.ExecAsync(worker, "create role r578_probe nologin", Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, role.SqlState);
    }

    [Fact]
    [Trait("Requirement", "R-578")]
    public async Task R578_migrate_gives_cp_worker_exactly_its_list_again_and_removes_a_right_added_by_hand()
    {
        await using (var owner = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(owner, $"grant delete on cp.tenants to {ControlPlaneAdmin.WorkerRole}", Ct);
            await TenancyFixture.ExecAsync(owner, $"grant select on cp.platform_credentials to {ControlPlaneAdmin.WorkerRole}", Ct);
            // Review R-578 L3: rights on single columns added by hand go too (a licence's claims and signature, a person's name, a customer's status).
            await TenancyFixture.ExecAsync(owner, $"grant update (claims, signature) on cp.entitlements to {ControlPlaneAdmin.WorkerRole}", Ct);
            await TenancyFixture.ExecAsync(owner, $"grant select (display_name) on cp.platform_users to {ControlPlaneAdmin.WorkerRole}", Ct);
            await TenancyFixture.ExecAsync(owner, $"grant insert (status) on cp.tenants to {ControlPlaneAdmin.WorkerRole}", Ct);
        }

        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).BootstrapAsync(fx.Migrations, fx.Admin.Email, "Platform Admin", Ct);
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).BootstrapAsync(fx.Migrations, fx.Admin.Email, "Platform Admin", Ct); // twice: the same rights

        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var tables = new List<string>();
        await using (var command = new NpgsqlCommand("""
            select table_schema || '.' || table_name || ':' || string_agg(privilege_type, ',' order by privilege_type)
            from information_schema.role_table_grants where grantee = $1 and table_schema = 'cp' group by table_schema, table_name order by 1
            """, cp))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = ControlPlaneAdmin.WorkerRole });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        // Table-wide rights only on the tables the list names table-wide; the column rights are checked below.
        Assert.Equal(
            [
                "cp.audit_anchors:INSERT,SELECT", "cp.db_clusters:SELECT", "cp.entitlements:SELECT", "cp.licence_revocations:SELECT", "cp.license_events:INSERT,SELECT", "cp.platform_audit:INSERT",
                "cp.signing_keys:SELECT", "cp.tenant_databases:SELECT", "cp.tenant_domains:SELECT", "cp.tenant_module_versions:SELECT", "cp.tenants:SELECT",
                "cp.usage_meters:INSERT,SELECT",
            ],
            tables);
        var columns = new List<string>();
        await using (var command = new NpgsqlCommand("""
            select table_name || '.' || privilege_type || ':' || string_agg(column_name, ',' order by column_name)
            from information_schema.column_privileges c
            where grantee = $1 and table_schema = 'cp'
              and not exists (select 1 from information_schema.role_table_grants t where t.grantee = c.grantee and t.table_schema = c.table_schema
                                and t.table_name = c.table_name and t.privilege_type = c.privilege_type)
            group by table_name, privilege_type order by 1
            """, cp))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = ControlPlaneAdmin.WorkerRole });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                columns.Add(reader.GetString(0));
            }
        }

        // Every column right of every kind beyond the table-wide ones (review R-578 L3: not only update).
        Assert.Equal(
            [
                "entitlements.UPDATE:row_version,state_since,status,updated_at,updated_by", "platform_users.SELECT:email,id,is_deleted,role,status",
                "tenants.UPDATE:licence_time_seen", // S1.74a-r1 (R-1256): the clock high-water mark only
                "usage_meters.UPDATE:as_of,row_version,updated_at,updated_by,value",
            ],
            columns);
        Assert.Equal(5, await TenancyFixture.CountAsync(cp, "select count(*) from information_schema.column_privileges where grantee = $1 and table_schema = 'cp' and table_name = 'platform_users' and privilege_type = 'SELECT'", Ct, ControlPlaneAdmin.WorkerRole));

        // Review R-578 L3: what the worker's login can really do on each table, however it got the right (the role, PUBLIC or another role):
        // exactly the table-wide rights above, no more.
        var effective = new List<string>();
        await using (var command = new NpgsqlCommand("""
            select 'cp.' || c.relname || ':' || string_agg(p.priv, ',' order by p.priv)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            cross join unnest(array['DELETE', 'INSERT', 'REFERENCES', 'SELECT', 'TRIGGER', 'TRUNCATE', 'UPDATE']) as p(priv)
            where n.nspname = 'cp' and c.relkind in ('r', 'p', 'v', 'm') and has_table_privilege($1, c.oid, p.priv)
            group by c.relname order by 1
            """, cp))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = fx.WorkerLogin });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                effective.Add(reader.GetString(0));
            }
        }

        Assert.Equal(tables, effective);
    }

    [Fact]
    [Trait("Requirement", "R-578")]
    public async Task R578_L2_the_login_check_names_a_login_broader_than_cp_worker()
    {
        var owner = await ControlPlaneLoginCheck.InspectAsync(fx.Options, Ct);
        Assert.True(owner.TooBroad, "the migrator's owner login must be reported as broader than cp_worker");
        Assert.True(owner.OwnsSchema || owner.Superuser || owner.CreateRole);

        var worker = await ControlPlaneLoginCheck.InspectAsync(fx.WorkerOptions, Ct);
        Assert.Equal(fx.WorkerLogin, worker.Login);
        Assert.False(worker.TooBroad);
        Assert.False(worker.Superuser || worker.CreateRole || worker.OwnsSchema);

        // The worker host's start-up service logs a warning for the broad login and none for the narrow one; it never stops the host.
        var broadLog = new ListLogger<Erp.Host.Worker.ControlPlaneLoginCheckService>();
        await new Erp.Host.Worker.ControlPlaneLoginCheckService(fx.Options, fx.Secrets, broadLog).StartAsync(Ct);
        Assert.Contains(broadLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("broader than the role cp_worker", StringComparison.Ordinal));

        var narrowLog = new ListLogger<Erp.Host.Worker.ControlPlaneLoginCheckService>();
        await new Erp.Host.Worker.ControlPlaneLoginCheckService(fx.WorkerOptions, new Erp.Kernel.Infrastructure.ControlPlane.Secrets.HostSecretStore(new Erp.Kernel.Infrastructure.ControlPlane.Secrets.EncryptedFileSecretStore(fx.TempFile("x2-empty.bin"), new byte[32])), narrowLog).StartAsync(Ct);
        Assert.DoesNotContain(narrowLog.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Contains(narrowLog.Entries, e => e.Message.Contains(fx.WorkerLogin + " is narrow", StringComparison.Ordinal));
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static async Task<Guid> RunAsync(JobRig rig, string job)
    {
        var run = await rig.QueueAsync(job, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        return run;
    }
}
