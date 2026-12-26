using System.Diagnostics;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Npgsql;

namespace Erp.IntegrationTests.Drill;

/// <summary>
/// The operator script <c>build/release/put-in-service.sh</c> (slice S1.76d, R-2394, R-2404, R-2409; runbook <c>docs/runbooks/tenant-backup-restore.md</c>): a customer
/// goes back to a restored backup. The script is run as an operator runs it, against the fixture's control plane and server. A <c>psql</c> of the test's own, first
/// on the path, loses the connection to the control database at the moment the switch is made: before it, after it, or for good.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "NFR-17")]
public sealed class PutInServiceTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlConnectionStringBuilder Server => new(fx.AdminConnectionString);

    private async Task ServerAsync(string sql)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        await c.OpenAsync(Ct);
        await TenancyFixture.ExecAsync(c, sql, Ct);
    }

    private async Task<bool> ExistsAsync(string database)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        await c.OpenAsync(Ct);
        return await TenancyFixture.CountAsync(c, "select count(*) from pg_database where datname = $1", Ct, database) == 1;
    }

    private async Task<(string Name, string Status, long Version)> RowAsync(string code)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await using var command = new NpgsqlCommand("select d.database_name, d.status, d.row_version from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", cp);
        command.Parameters.Add(new NpgsqlParameter { Value = code });
        await using var r = await command.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return (r.GetString(0), r.GetString(1), r.GetInt64(2));
    }

    /// <summary>Runs the script; <paramref name="line"/> is what the test's psql does around the one call that makes the switch.</summary>
    private async Task<(int Exit, string Said)> RunAsync(string code, string restored, string line = "exec \"$REAL\" \"$@\"")
    {
        NpgsqlConnection.ClearAllPools(); // the script refuses while a host is still connected
        var folder = fx.TempFile("psql-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var psql = Path.Combine(folder, "psql");
        await File.WriteAllTextAsync(psql, $$"""
            #!/bin/bash
            REAL="$(PATH="${PATH#*:}" command -v psql)"; LOST="{{folder}}/lost"
            [[ " $* " == *" -d $CONTROL "* ]] && [ -e "$LOST" ] && { echo "connection refused (test)" >&2; exit 2; }
            if [[ "$*" == *versions=* ]]; then {{line}}; fi
            exec "$REAL" "$@"
            """.Replace("\r", string.Empty, StringComparison.Ordinal), Ct);
        if (!OperatingSystem.IsWindows()) // the operator scripts are for Linux servers
        {
            File.SetUnixFileMode(psql, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var server = Server;
        var control = new NpgsqlConnectionStringBuilder(fx.Options.ConnectionString).Database!;
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[]
        {
            Path.Combine(MigratedDatabases.Root, "build", "release", "put-in-service.sh"), "--code", code, "--restored", restored, "--pg-host", server.Host!,
            "--pg-port", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--pg-admin-user", server.Username!, "--cp-database", control,
        })
        {
            start.ArgumentList.Add(a);
        }

        start.Environment["PATH"] = folder + ":" + Environment.GetEnvironmentVariable("PATH");
        start.Environment["CONTROL"] = control;
        start.Environment["ERP_PG_ADMIN_PASSWORD"] = server.Password;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await output + await error);
    }

    [Fact]
    public async Task NFR_17_R_2404_R_2409_a_customer_goes_back_after_a_failed_upgrade_and_a_lost_connection_never_leaves_it_between_two_databases()
    {
        var code = "pis" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var original = (await RowAsync(code)).Name;
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var dump = fx.TempFile(code + ".dump.enc");
        var backup = new TenantBackup(fx.Options, fx.Secrets, fx.Clock, Environment.GetEnvironmentVariable("ERP_PG_BIN"));
        await backup.BackupAsync(fx.Admin, code, dump, key, Ct);
        var copy = TenancyFixture.RestoreTarget(code);
        Assert.True((await backup.RestoreAsync(fx.Admin, code, dump, copy, key, Ct)).Verified);
        var owner = TenantLogins.LoginName(code, TenantLogins.Owner);
        NpgsqlConnection.ClearAllPools();
        await ServerAsync($"create database {copy}_b template {copy} owner {owner}");
        await ServerAsync($"create database {copy}_c template {copy} owner {owner}");

        // An upgrade that failed: closed, and the control plane counts scripts of a newer release.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                update cp.tenant_databases d set status = 'maintenance', maintenance_reason = 'migrate: migration_failed', maintenance_since = now() from cp.tenants t where t.id = d.tenant_id and t.code = $1
                """, Ct, code);
            await TenancyFixture.ExecAsync(cp, """
                update cp.tenant_module_versions v set files_count = 9999, files_digest = 'newer' from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where d.id = v.tenant_database_id and t.code = $1
                """, Ct, code);
        }

        var inService = new List<string>();
        try
        {
            // The connection is lost before the change: the customer is where it was, and so is the copy.
            var before = await RowAsync(code);
            var (exit, said) = await RunAsync(code, copy, "exit 2");
            Assert.True(exit == 2 && said.Contains("nothing was changed", StringComparison.Ordinal), $"{exit}: {said}");
            Assert.Equal(before, await RowAsync(code));
            Assert.True(await ExistsAsync(copy) && await ExistsAsync(original));

            // The ordinary way back: open again, on the copy, with the scripts the copy ran, so the next upgrade takes the customer.
            (exit, said) = await RunAsync(code, copy);
            Assert.True(exit == 0, $"{exit}: {said}");
            var now = await RowAsync(code);
            inService.Add(now.Name);
            Assert.Equal("ready", now.Status);
            Assert.StartsWith("erp_rb_" + code + "_", now.Name, StringComparison.Ordinal);
            Assert.True(await ExistsAsync(now.Name) && await ExistsAsync(original) && !await ExistsAsync(copy));
            await using (var cp = await fx.OpenControlPlaneAsync(Ct))
            {
                var recorded = new Dictionary<string, (int Count, string Digest)>(StringComparer.Ordinal);
                await using (var command = new NpgsqlCommand("select v.module_id, v.files_count, v.files_digest from cp.tenant_module_versions v join cp.tenant_databases d on d.id = v.tenant_database_id join cp.tenants t on t.id = d.tenant_id where t.code = $1", cp))
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = code });
                    await using var r = await command.ExecuteReaderAsync(Ct);
                    while (await r.ReadAsync(Ct))
                    {
                        recorded.Add(r.GetString(0), (r.GetInt32(1), r.GetString(2)));
                    }
                }

                await using var customer = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = now.Name, Pooling = false }.ConnectionString);
                await customer.OpenAsync(Ct);
                var ran = new List<(string, string, string)>();
                await using (var command = new NpgsqlCommand("select module_id, script_name, version from meta.schema_history", customer))
                await using (var r = await command.ExecuteReaderAsync(Ct))
                {
                    while (await r.ReadAsync(Ct))
                    {
                        ran.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
                    }
                }

                // The script's checksum is the product's own rule: otherwise the fleet would always, or never, see the customer as waiting.
                Assert.Equal(ModuleFiles.Of(ran).ToDictionary(m => m.Key, m => (m.Value.Count, m.Value.Digest), StringComparer.Ordinal), recorded);
                Assert.Equal(1L, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit a join cp.tenants t on t.id = a.tenant_id where t.code = $1 and a.action = 'tenant.put_in_service'", Ct, code));
            }

            // The customer's own login works on it.
            await using (var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct))
            {
                Assert.True(await TenancyFixture.CountAsync(rw, "select count(*) from iam.users", Ct) > 0);
            }

            // The connection is lost just after the change was made (review of #422, R1): the copy keeps the name the control database serves.
            (exit, said) = await RunAsync(code, copy + "_b", "\"$REAL\" \"$@\"; exit 2");
            Assert.True(exit == 0 && said.Contains("the control database confirms it", StringComparison.Ordinal), $"{exit}: {said}");
            now = await RowAsync(code);
            inService.Add(now.Name);
            Assert.True(await ExistsAsync(now.Name) && !await ExistsAsync(copy + "_b"));

            // Lost for good: nobody can be asked, so nothing is taken back and nothing is claimed. Running it again answers the question.
            (exit, said) = await RunAsync(code, copy + "_c", "\"$REAL\" \"$@\"; touch \"$LOST\"; exit 2");
            Assert.True(exit == 4 && !said.Contains("nothing was changed", StringComparison.Ordinal), $"{exit}: {said}");
            now = await RowAsync(code);
            inService.Add(now.Name);
            Assert.Contains(now.Name, said, StringComparison.Ordinal);
            Assert.True(await ExistsAsync(now.Name));
            (exit, said) = await RunAsync(code, now.Name);
            Assert.True(exit == 2 && said.Contains("--restored is the database in service", StringComparison.Ordinal), $"{exit}: {said}");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            foreach (var database in inService.Concat([copy + "_b", copy + "_c"]))
            {
                await ServerAsync($"drop database if exists {database} with (force)");
            }
        }
    }
}
