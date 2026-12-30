using System.Security.Cryptography;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// Slice S1.74a-r1 (FR-KRN-TEN-06, ruling R-1252): a customer's database moves to another cluster and region only through an approved request; the copy is
/// verified table by table before one switch; the customer's data is all there afterwards and the source is kept; a full or draining target is refused.
/// The second cluster is registered on the same test server (its database then takes a name of its own).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TenantMoveTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<PlatformActor> PersonAsync(string role)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);
        var email = $"move-{role}-{Guid.NewGuid():N}"[..30] + "@vendor.test";
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'Move test', $4, true, 'active', $3, $1, $3, $1)
            """, Ct, id, email, now, role);
        return new PlatformActor(id, email, role);
    }

    [Fact]
    public async Task FR_KRN_TEN_06_an_approved_move_restores_verifies_and_switches_cluster_and_region_and_the_customer_keeps_every_row()
    {
        var code = "mv" + Guid.NewGuid().ToString("N")[..6];
        fx.Track(code);
        await fx.ProvisionAsync(code, Ct);
        var target = "it2-" + fx.Suffix + Guid.NewGuid().ToString("N")[..4];
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddClusterAsync(fx.Admin, target, "pk-2", server.Host!, server.Port, 50, new DatabaseCredential(server.Username!, server.Password!), Ct);
        var moves = new TenantMoves(fx.Options, fx.Secrets, fx.Clock);
        var folder = Path.Combine(Path.GetTempPath(), "erp-move-" + Guid.NewGuid().ToString("N"));
        var key = RandomNumberGenerator.GetBytes(32);

        // No approved request: refused, nothing changed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => moves.MoveAsync(fx.Admin, code, target, folder, key, Environment.GetEnvironmentVariable("ERP_PG_BIN"), Ct));
        var requestId = await moves.AskAsync(fx.Admin, code, target, "capacity", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => moves.AskAsync(fx.Admin, code, target, "again", Ct)); // one open request at a time

        // The asker never approves; another platform admin does, and the approval itself moves nothing.
        var requests = new PlatformRequests(fx.Options, fx.Clock, null!, new TenantLifecycle(fx.Options, fx.Clock), new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations));
        Assert.False((await requests.ApproveAsync(new PlatformCaller(fx.Admin.Id, Guid.NewGuid(), fx.Admin.Email, "Admin", fx.Admin.Role), requestId, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        var approver = await PersonAsync(PlatformRoles.PlatformAdmin);
        Assert.True((await requests.ApproveAsync(new PlatformCaller(approver.Id, Guid.NewGuid(), approver.Email, "Approver", approver.Role), requestId, "ok", PlatformRequestInfo.CommandLine, Ct)).Done);
        var before = await CountsAsync(code);
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await OwnWork.AskedForAsync(owner, Ct); // review point R-3771
        }

        var outcome = await moves.MoveAsync(fx.Admin, code, target, folder, key, Environment.GetEnvironmentVariable("ERP_PG_BIN"), Ct);
        Assert.True(outcome.Switched, outcome.FailureCode);
        Assert.True(outcome.TablesCompared > 50);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(target, await TenancyFixture.ScalarTextAsync(cp,
                "select c.name from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code));
            Assert.Equal("pk-2", await TenancyFixture.ScalarTextAsync(cp, "select region_code from cp.tenants where code = $1", Ct, code));
            Assert.Equal("ready", await TenancyFixture.ScalarTextAsync(cp,
                "select d.status from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code));
            Assert.Equal("applied", await TenancyFixture.ScalarTextAsync(cp, "select status from cp.platform_requests where id = $1", Ct, requestId));
        }

        // The customer is served from the new database with every row, and the source is kept for the operator (no login of the customer reaches it).
        Assert.Equal(before, await CountsAsync(code));
        var move = Assert.Single(await moves.ListAsync(code, Ct));
        Assert.Equal(TenantMoves.Switched, move.Status);
        Assert.NotEqual(move.FromDatabase, move.ToDatabase);
        await OwnWork.StandsInAsync(fx.AdminConnectionString, move.ToDatabase, Ct);
        Assert.Contains("\"mismatches\": 0", move.Verification!, StringComparison.Ordinal);
        await using (var admin = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
            Assert.Equal(1, await TenancyFixture.CountAsync(admin, "select count(*) from pg_database where datname = $1", Ct, move.FromDatabase));
            Assert.Equal(0, await TenancyFixture.CountAsync(admin, "select count(*)::int from (select has_database_privilege($1, $2, 'connect') as ok) x where ok", Ct,
                TenantLogins.LoginName(code, TenantLogins.ReadWrite), move.FromDatabase));
        }

        // A draining target is refused for the next move.
        await moves.SetClusterStatusAsync(fx.Admin, target, "draining", Ct);
        var back = await Assert.ThrowsAsync<InvalidOperationException>(() => moves.AskAsync(fx.Admin, code, target, "back", Ct));
        Assert.Contains("already on cluster", back.Message, StringComparison.Ordinal);
        var other = "mw" + Guid.NewGuid().ToString("N")[..6];
        fx.Track(other);
        await fx.ProvisionAsync(other, Ct);
        Assert.Contains("does not accept", (await Assert.ThrowsAsync<InvalidOperationException>(() => moves.AskAsync(fx.Admin, other, target, "x", Ct))).Message, StringComparison.Ordinal);
        await moves.SetClusterStatusAsync(fx.Admin, target, "retired", Ct);

        // Clean-up for the fixture, which drops the customer's usual database name: the moved copy has a name of its own on this shared test server.
        await using var cleanup = new NpgsqlConnection(fx.AdminConnectionString);
        await cleanup.OpenAsync(Ct);
        await TenancyFixture.ExecAsync(cleanup, $"drop database if exists \"{move.ToDatabase}\" with (force)", Ct);
    }

    /// <summary>A customer, a second cluster on the test server and an approved move request (by another platform admin).</summary>
    private async Task<(string Code, string Target, Guid RequestId)> ApprovedMoveAsync(string prefix)
    {
        var code = prefix + Guid.NewGuid().ToString("N")[..6];
        fx.Track(code);
        await fx.ProvisionAsync(code, Ct);
        var target = "it2-" + fx.Suffix + Guid.NewGuid().ToString("N")[..4];
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddClusterAsync(fx.Admin, target, "pk-2", server.Host!, server.Port, 50, new DatabaseCredential(server.Username!, server.Password!), Ct);
        var requestId = await new TenantMoves(fx.Options, fx.Secrets, fx.Clock).AskAsync(fx.Admin, code, target, "capacity", Ct);
        var requests = new PlatformRequests(fx.Options, fx.Clock, null!, new TenantLifecycle(fx.Options, fx.Clock), new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations));
        var approver = await PersonAsync(PlatformRoles.PlatformAdmin);
        Assert.True((await requests.ApproveAsync(new PlatformCaller(approver.Id, Guid.NewGuid(), approver.Email, "Approver", approver.Role), requestId, "ok", PlatformRequestInfo.CommandLine, Ct)).Done);
        return (code, target, requestId);
    }

    /// <summary>Where the customer is served from, its database status, whether its read-write login may connect to the source, and whether the copy exists.</summary>
    private async Task<(string Cluster, string Status, bool SourceConnect, bool CopyExists)> StateAsync(string code, string? copy)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var cluster = await TenancyFixture.ScalarTextAsync(cp,
            "select c.name from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code);
        var status = await TenancyFixture.ScalarTextAsync(cp,
            "select d.status from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code);
        var source = await TenancyFixture.ScalarTextAsync(cp,
            "select d.database_name from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code);
        await using var admin = new NpgsqlConnection(fx.AdminConnectionString);
        await admin.OpenAsync(Ct);
        var connect = await TenancyFixture.CountAsync(admin, "select count(*)::int from (select has_database_privilege($1, $2, 'connect') as ok) x where ok", Ct,
            TenantLogins.LoginName(code, TenantLogins.ReadWrite), source) == 1;
        var exists = copy is not null && await TenancyFixture.CountAsync(admin, "select count(*) from pg_database where datname = $1", Ct, copy) == 1;
        return (cluster, status, connect, exists);
    }

    [Fact]
    public async Task FR_KRN_TEN_06_review_M6_a_copy_that_differs_switches_nothing_drops_the_copy_and_the_source_serves_again()
    {
        var (code, target, requestId) = await ApprovedMoveAsync("mf");
        string? copy = null;
        // After the restore, before the comparison: one more row in the copy than the backup recorded.
        var moves = new TenantMoves(fx.Options, fx.Secrets, fx.Clock, async (database, ct) =>
        {
            copy = database;
            var cs = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = database }.ConnectionString;
            await using var c = new NpgsqlConnection(cs);
            await c.OpenAsync(ct);
            await TenancyFixture.ExecAsync(c, "create table public.extra_row (n int); insert into public.extra_row values (1)", ct);
        });
        var sourceCluster = (await StateAsync(code, null)).Cluster;
        var outcome = await moves.MoveAsync(fx.Admin, code, target, Path.Combine(Path.GetTempPath(), "erp-move-" + Guid.NewGuid().ToString("N")), RandomNumberGenerator.GetBytes(32),
            Environment.GetEnvironmentVariable("ERP_PG_BIN"), Ct);
        Assert.False(outcome.Switched);
        Assert.Equal("verification", outcome.FailureCode);
        Assert.Contains("public.extra_row", outcome.Differences);
        Assert.Equal((sourceCluster, "ready", true, false), await StateAsync(code, copy)); // nothing switched, the source serves, the copy is gone
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        Assert.Equal("failed", await TenancyFixture.ScalarTextAsync(cp, "select status from cp.platform_requests where id = $1", Ct, requestId));
        Assert.Equal(TenantMoves.Failed, Assert.Single(await moves.ListAsync(code, Ct)).Status);
        await new TenantMoves(fx.Options, fx.Secrets, fx.Clock).SetClusterStatusAsync(fx.Admin, target, "retired", Ct);
    }

    [Fact]
    public async Task FR_KRN_TEN_06_review_M3_a_move_stopped_half_way_is_recovered_by_move_abort_and_the_request_stays_usable()
    {
        var (code, target, requestId) = await ApprovedMoveAsync("ma");
        var sourceCluster = (await StateAsync(code, null)).Cluster;
        string? copy = null;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // The move's process "dies" after the restore: its hold is cut, and it never comes back while the operator recovers. While it is held nobody ends it (R-3720).
        var moves = new TenantMoves(fx.Options, fx.Secrets, fx.Clock, async (database, ct) =>
        {
            copy = database;
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        var running = moves.MoveAsync(fx.Admin, code, target, Path.Combine(Path.GetTempPath(), "erp-move-" + Guid.NewGuid().ToString("N")), RandomNumberGenerator.GetBytes(32),
            Environment.GetEnvironmentVariable("ERP_PG_BIN"), stop.Token);
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(5), Ct);
        Assert.Equal((sourceCluster, "maintenance", false, true), await StateAsync(code, copy)); // the stranded state the review describes

        var operatorMoves = new TenantMoves(fx.Options, fx.Secrets, fx.Clock);
        await Assert.ThrowsAsync<ArgumentException>(() => operatorMoves.AbortAsync(fx.Admin, code, " ", Ct));
        await Assert.ThrowsAsync<TenantMoveRunsException>(() => operatorMoves.AbortAsync(fx.Admin, code, "too early", Ct));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.CountAsync(cp, "select count(pg_terminate_backend(pid))::int from pg_stat_activity where application_name = 'erp-tenant_move' and datname = current_database()", Ct);
            while (await TenancyFixture.CountAsync(cp, "select count(*)::int from pg_stat_activity where application_name = 'erp-tenant_move' and datname = current_database()", Ct) > 0)
            {
                await Task.Delay(20, Ct);
            }
        }

        var aborted = await operatorMoves.AbortAsync(fx.Admin, code, "operator session lost", Ct);
        Assert.False(aborted.WasSwitched);
        Assert.True(aborted.TargetDropped);
        Assert.Equal((sourceCluster, "ready", true, false), await StateAsync(code, copy));
        await Assert.ThrowsAsync<InvalidOperationException>(() => operatorMoves.AbortAsync(fx.Admin, code, "again", Ct)); // nothing running any more
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal("approved", await TenancyFixture.ScalarTextAsync(cp, "select status from cp.platform_requests where id = $1", Ct, requestId));
            Assert.Equal("failed:interrupted", await TenancyFixture.ScalarTextAsync(cp,
                "select m.status || ':' || m.failure_code from cp.tenant_moves m join cp.tenants t on t.id = m.tenant_id where t.code = $1", Ct, code));
        }

        // A stop in this process (cancellation) cleans up the same way and also leaves the request usable.
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal((sourceCluster, "ready", true, false), await StateAsync(code, copy));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal("approved", await TenancyFixture.ScalarTextAsync(cp, "select status from cp.platform_requests where id = $1", Ct, requestId));
        }

        await operatorMoves.SetClusterStatusAsync(fx.Admin, target, "retired", Ct);
    }

    /// <summary>Row counts of the customer's own tables, read through the database the control plane names now.</summary>
    private async Task<string> CountsAsync(string code)
    {
        await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        return await TenancyFixture.ScalarTextAsync(owner, """
            select string_agg(format('%s=%s', t, (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from %s', t), false, true, '')))[1]::text), ',' order by t)
            from (select format('%I.%I', schemaname, tablename) as t from pg_tables where schemaname in ('org', 'iam', 'cfg', 'aud', 'meta')) x
            """, Ct);
    }
}
