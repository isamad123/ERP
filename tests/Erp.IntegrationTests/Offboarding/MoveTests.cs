using System.Net;
using System.Security.Cryptography;
using Erp.Host.Migrator;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Offboarding;

/// <summary>A move is ended only when nobody runs it (G19, R-3720; FR-KRN-TEN-06): asked on the console's page, by the operator's command and of the service itself, with a move that runs in another process.</summary>
[Collection(TenancyGroup.Name)]
public sealed class MoveTests(TenancyFixture fx) : IAsyncLifetime
{
    private readonly string _backups = Directory.CreateTempSubdirectory("erp-moves-").FullName;
    private readonly List<string> _made = [];
    private PlatformHarness h = null!;
    private PlatformPerson _person = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        h = await PlatformHarness.StartOperationsAsync(fx, Ct);
        _person = await h.PersonAsync(PlatformRoles.Provisioning, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await h.DisposeAsync();
        await using (var server = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await server.OpenAsync(CancellationToken.None);
            foreach (var database in _made)
            {
                await TenancyFixture.ExecAsync(server, $"drop database if exists \"{database}\" with (force)", CancellationToken.None);
            }
        }

        await using (var cp = await fx.OpenControlPlaneAsync(CancellationToken.None))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'retired' where name like 'mvt-%'", CancellationToken.None);
        }

        Directory.Delete(_backups, recursive: true);
    }

    /// <summary>A customer, a second server (the test server by its other address) and an approved move.</summary>
    private async Task<(string Code, string Target)> ApprovedAsync()
    {
        var code = "mo" + Guid.NewGuid().ToString("N")[..8];
        fx.Track(code);
        await fx.ProvisionAsync(code, Ct);
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        var target = "mvt-" + code;
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddClusterAsync(fx.Admin, target, "pk-1", server.Host is "localhost" ? "127.0.0.1" : server.Host!, server.Port, 50, new DatabaseCredential(server.Username!, server.Password!), Ct);
        var request = await new TenantMoves(fx.Options, fx.Secrets, fx.Clock).AskAsync(fx.Admin, code, target, "capacity", Ct);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.platform_requests set status = 'approved', decided_by = $2, decided_at = $3 where id = $1", Ct, request, _person.Id, fx.Clock.UtcNow);
        return (code, target);
    }

    /// <summary>A move in another process, held after its copy was made and before it is compared.</summary>
    private async Task<(Task<TenantMoveOutcome> Outcome, string Copy, TaskCompletionSource GoOn)> RunningAsync(string code, string target)
    {
        var reached = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = new TenantMoves(fx.Options, fx.Secrets, fx.Clock, async (database, ct) =>
        {
            reached.SetResult(database);
            await goOn.Task.WaitAsync(ct);
        }).MoveAsync(fx.Admin, code, target, _backups, RandomNumberGenerator.GetBytes(32), Environment.GetEnvironmentVariable("ERP_PG_BIN"), Ct);
        var first = await Task.WhenAny(reached.Task, outcome);
        Assert.True(first == reached.Task, outcome.IsCompletedSuccessfully ? outcome.Result.FailureCode : outcome.Exception?.ToString());
        var copy = await reached.Task;
        _made.Add(copy);
        return (outcome, copy, goOn);
    }

    /// <summary>The operator's command, as a person of the vendor types it.</summary>
    private async Task<(int Exit, string Output, string Errors)> CommandAsync(params string[] args)
    {
        var names = new Dictionary<string, string?>
        {
            ["ERP_CONTROL_PLANE"] = fx.Options.ConnectionString, ["ERP_SECRETS_FILE"] = fx.SecretsFile, ["ERP_SECRETS_KEY"] = fx.SecretsKeyBase64, ["ERP_MIGRATIONS_ROOT"] = Infrastructure.MigratedDatabases.Root,
            ["ERP_BACKUP_FOLDER"] = _backups, ["ERP_BACKUP_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var saved = names.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in names)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            // Every command takes an authenticator code of its own: a code is good once.
            await using (var cp = await fx.OpenControlPlaneAsync(Ct))
            {
                await TenancyFixture.ExecAsync(cp, "update cp.platform_mfa_devices set last_used_at = null where platform_user_id = $1", Ct, _person.Id);
            }

            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await OperatorCommands.RunAsync([.. args, "--as", _person.Email, "--otp", Kernel.Domain.Identity.Totp.Code(_person.Secret, Kernel.Domain.Identity.Totp.StepAt(DateTimeOffset.UtcNow))], output, errors, Ct);
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            foreach (var (k, v) in saved)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }

    private async Task<(string Cluster, string Database, string Status, bool Reachable, string Move)> CustomerAsync(string code)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var row = (await TenancyFixture.ScalarTextAsync(cp, """
            select c.name || '|' || d.database_name || '|' || d.status || '|' || coalesce((select m.status || coalesce(':' || m.failure_code, '') from cp.tenant_moves m where m.tenant_id = t.id order by m.started_at desc limit 1), '')
            from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'
            """, Ct, code)).Split('|');
        await using var server = new NpgsqlConnection(fx.AdminConnectionString);
        await server.OpenAsync(Ct);
        var reachable = await TenancyFixture.CountAsync(server, "select count(*)::int from pg_database where datname = $2 and has_database_privilege($1, datname, 'connect')", Ct, TenantLogins.LoginName(code, TenantLogins.ReadWrite), row[1]) == 1;
        return (row[0], row[1], row[2], reachable, row[3]);
    }

    private async Task<bool> ExistsAsync(string database)
    {
        await using var server = new NpgsqlConnection(fx.AdminConnectionString);
        await server.OpenAsync(Ct);
        return await TenancyFixture.CountAsync(server, "select count(*)::int from pg_database where datname = $1", Ct, database) == 1;
    }

    [Fact]
    public async Task G19_R_3720_FR_KRN_TEN_06_a_move_that_runs_elsewhere_is_not_called_cut_off_and_nobody_can_end_it_or_begin_another()
    {
        var (code, target) = await ApprovedAsync();
        var before = await CustomerAsync(code);
        var (outcome, copy, goOn) = await RunningAsync(code, target);
        var path = $"/api/platform/customers/{code}";

        Assert.False((await h.GetConsoleAsync(path + "/move", _person.AccessToken, Ct)).Json.GetProperty("cutOff").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync(path + "/move-abort", new { reason = "looks stuck" }, _person.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync(path + "/move", new { }, _person.AccessToken, Ct)).Status);
        foreach (var command in new[] { new[] { "tenant", "move-abort", "--tenant", code, "--reason", "looks stuck" }, ["tenant", "move", "--tenant", code, "--cluster", target] })
        {
            var (exit, output, errors) = await CommandAsync(command);
            Assert.True(exit != 0 && errors.Contains("is running in another process", StringComparison.Ordinal), output + errors);
        }

        Assert.Equal((before.Cluster, before.Database, "maintenance", false, "running"), await CustomerAsync(code));
        goOn.SetResult();
        var ended = await outcome;
        Assert.True(ended.Switched, ended.FailureCode);
        Assert.Equal((target, copy, "ready", true, "switched"), await CustomerAsync(code));
        Assert.True(await ExistsAsync(before.Database)); // kept for the operator
        Assert.Contains("no move running", (await CommandAsync("tenant", "move-abort", "--tenant", code, "--reason", "after it ended")).Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task G19_R_3720_FR_KRN_TEN_06_a_move_whose_hold_is_gone_can_be_ended_and_then_switches_nothing_any_more(bool byCommand)
    {
        var (code, target) = await ApprovedAsync();
        var before = await CustomerAsync(code);
        var (outcome, copy, goOn) = await RunningAsync(code, target);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            // The process lost its line to the control plane; whether it still lives nobody can say.
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(pg_terminate_backend(pid))::int from pg_stat_activity where application_name = 'erp-tenant_move' and datname = current_database()", Ct));
        }

        var path = $"/api/platform/customers/{code}";
        while (!(await h.GetConsoleAsync(path + "/move", _person.AccessToken, Ct)).Json.GetProperty("cutOff").GetBoolean())
        {
            await Task.Delay(50, Ct); // the server lets go of the hold when the ended session is gone
        }

        if (byCommand)
        {
            var (exit, output, errors) = await CommandAsync("tenant", "move-abort", "--tenant", code, "--reason", "server stopped");
            Assert.True(exit == 0 && output.Contains("copy on the target was dropped", StringComparison.Ordinal), output + errors);
        }
        else
        {
            var ended = await h.PostConsoleAsync(path + "/move-abort", new { reason = "server stopped" }, _person.AccessToken, Ct);
            Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        }

        Assert.Equal((before.Cluster, before.Database, "ready", true, "failed:interrupted"), await CustomerAsync(code));
        Assert.False(await ExistsAsync(copy));

        // It lives after all and goes on: the customer stays where they work, and nothing of theirs is closed again.
        goOn.SetResult();
        var late = await outcome;
        Assert.Equal((false, TenantMoves.EndedElsewhere), (late.Switched, late.FailureCode));
        Assert.Equal((before.Cluster, before.Database, "ready", true, "failed:interrupted"), await CustomerAsync(code));
    }

    [Theory]
    [InlineData("update cp.tenant_moves set status = 'failed', failure_code = 'interrupted' where status = 'running' and tenant_id = $1", "ready", "failed:interrupted")]
    [InlineData("update cp.tenant_databases set status = 'ready' where tenant_id = $1 and env_type = 'production'", "ready", "failed:ended")]
    public async Task G19_R_3720_FR_KRN_TEN_06_the_switch_itself_asks_whether_the_move_still_runs_and_the_customer_is_still_closed(string meanwhile, string status, string move)
    {
        var (code, target) = await ApprovedAsync();
        var before = await CustomerAsync(code);
        var (outcome, copy, goOn) = await RunningAsync(code, target);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var id = Guid.Parse(await TenancyFixture.ScalarTextAsync(cp, "select id::text from cp.tenants where code = $1", Ct, code));
            await TenancyFixture.ExecAsync(cp, meanwhile, Ct, id);
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases set status = 'ready' where tenant_id = $1 and env_type = 'production'", Ct, id);
        }

        goOn.SetResult();
        Assert.False((await outcome).Switched);
        var after = await CustomerAsync(code);
        Assert.Equal((before.Cluster, before.Database, status, move), (after.Cluster, after.Database, after.Status, after.Move));
        Assert.False(await ExistsAsync(copy));
    }

    [Theory]
    [InlineData("")]
    [InlineData("usual")]
    public async Task G19_R_3720_FR_KRN_TEN_06_ending_a_move_touches_no_database_but_the_copy_that_move_made(string named)
    {
        var (code, target) = await ApprovedAsync();
        var before = await CustomerAsync(code);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            // Its process went away before there was a copy.
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenant_moves (id, tenant_id, tenant_database_id, platform_request_id, from_cluster_id, to_cluster_id, from_region_code, to_region_code, from_database, to_database, started_by, started_at, status,
                    created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), t.id, d.id, (select r.id from cp.platform_requests r where r.tenant_id = t.id and r.kind = 'tenant_move'), d.db_cluster_id, (select c.id from cp.db_clusters c where c.name = $2), 'pk-1', 'pk-1',
                    d.database_name, $3, $4, now(), 'running', now(), $4, now(), $4
                from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production' where t.code = $1
                """, Ct, code, target, named.Length == 0 ? "" : before.Database, _person.Id);
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set status = 'maintenance' from cp.tenants t where t.id = d.tenant_id and t.code = $1", Ct, code);
        }

        var (exit, output, errors) = await CommandAsync("tenant", "move-abort", "--tenant", code, "--reason", "server stopped");
        Assert.True(exit == 0, errors);
        Assert.DoesNotContain("dropped", output, StringComparison.Ordinal);
        Assert.Equal((before.Cluster, before.Database, "ready", true, "failed:interrupted"), await CustomerAsync(code));
    }
}
