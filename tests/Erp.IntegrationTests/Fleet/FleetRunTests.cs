using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Fleet;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.IntegrationTests.Fleet;

/// <summary>
/// Slice S1.63a (FR-KRN-TEN-11, FR-ADM-PLT-05; rulings R-670 to R-676): fleet runs in batches with canaries first over real customer databases. A tenant
/// whose migration fails goes into maintenance and answers 503 while the others are migrated and keep answering; a failed canary stops the run before any
/// other tenant; an interrupted run resumes from its checkpoints without applying a migration twice; a run over production waits for a second platform
/// person; a rollback restores the pre-migration backup; no customer value reaches the control plane's error text.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FleetRunTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Alerts : IFleetAlerts
    {
        public ConcurrentQueue<FleetAlert> Seen { get; } = new();

        public Task NotifyAsync(FleetAlert alert, CancellationToken cancellationToken)
        {
            Seen.Enqueue(alert);
            return Task.CompletedTask;
        }
    }

    /// <summary>A release with one more kernel file that fails only in the named customers' databases, quoting a "customer value" in its error.</summary>
    private async Task<MigrationSet> ReleaseFailingForAsync(string version, params string[] failing)
    {
        var folder = Directory.CreateDirectory(fx.TempFile("fleet-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var names = string.Join(", ", failing.Select(c => $"'{TenantLogins.DatabaseName(c)}'"));
        await File.WriteAllTextAsync(Path.Combine(folder, $"V{version}__kernel__s163a_fleet_probe.sql"), $"""
            do $do$ begin
                if current_database() in ({(failing.Length == 0 ? "''" : names)}) then
                    raise exception 'customer value ahmad.khan@example.pk CNIC 35202-1234567-1' using constraint = 'ck_s163a_probe';
                end if;
            end $do$;
            create table if not exists meta.s163a_fleet_probe_{version} (id int primary key);
            """, Ct);
        return MigrationSet.FromRoot(MigratedDatabases.Root, [folder]);
    }

    private FleetService Fleet(MigrationSet migrations, Alerts? alerts = null, string? backupFolder = null, string? backupKey = null) =>
        new(new FleetOptions(fx.ApiOptions, fx.ConsoleOptions, fx.Secrets, fx.Clock, migrations, backupFolder, backupKey, Environment.GetEnvironmentVariable("ERP_PG_BIN"), alerts ?? new Alerts()),
            work => work(Ct));

    private static FleetPlanBody Plan(string[] tenants, string[]? canaries = null, decimal limit = 50m, bool backup = false, int batch = 2) =>
        new(canaries ?? [], false, batch, limit, 2, backup, false, tenants);

    private async Task<PlatformActor> PersonAsync(string role)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);
        var email = $"fleet-{role}-{Guid.NewGuid():N}"[..30] + "@vendor.test";
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'Fleet test', $4, true, 'active', $3, $1, $3, $1)
            """, Ct, id, email, now, role);
        return new PlatformActor(id, email, role);
    }

    private async Task<HttpStatusCode> StatusOfAsync(string code)
    {
        using var client = fx.Client(TenancyFixture.HostOf(code), fx.Token(code));
        using var response = await client.GetAsync("/api/org/companies", Ct);
        return response.StatusCode;
    }

    private async Task AbortOpenRunsAsync()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set status = 'aborted', finished_at = now() where status in ('planned', 'approval', 'running', 'paused')", Ct);
    }

    [Fact]
    public async Task FR_KRN_TEN_11_a_failing_tenant_goes_into_maintenance_without_stopping_the_others_and_a_retry_brings_it_back()
    {
        await AbortOpenRunsAsync();
        var (canary, bad, good) = ("fc" + fx.Suffix, "fb" + fx.Suffix, "fg" + fx.Suffix);
        foreach (var code in new[] { canary, bad, good })
        {
            await fx.ProvisionAsync(code, Ct);
        }

        var alerts = new Alerts();
        var release = await ReleaseFailingForAsync("209912310100", bad);
        var fleet = Fleet(release, alerts);
        var planned = await fleet.PlanAsync(fx.Admin, Plan([canary, bad, good], [canary]), PlatformRequestInfo.CommandLine, Ct);
        Assert.True(planned.Done, planned.Error);
        var run = planned.Run!;
        Assert.Equal(2, run.Batches);
        Assert.True(run.IncludesProduction);

        // A run over production waits for a second person; here the approval is simulated by moving it on directly through the request flow below.
        var started = await fleet.StartAsync(fx.Admin, run.Id, "S1.63a test release", PlatformRequestInfo.CommandLine, Ct);
        Assert.True(started.Done, started.Error);
        Assert.NotNull(started.RequestId);
        var asker = fx.Admin;
        var approver = await PersonAsync(PlatformRoles.PlatformAdmin);
        var requests = new PlatformRequests(fx.ApiOptions, fx.Clock, null!, new TenantLifecycle(fx.ConsoleOptions, fx.Clock), new EntitlementApplier(fx.ConsoleOptions, fx.Secrets, fx.Clock, release), fleet);
        var own = await requests.ApproveAsync(new PlatformCaller(asker.Id, Guid.NewGuid(), asker.Email, "Admin", asker.Role), started.RequestId!.Value, null, PlatformRequestInfo.CommandLine, Ct);
        Assert.Equal(PlatformRequestErrors.OwnRequest, own.Error); // FR-XM-32 by analogy: nobody approves their own start
        var approved = await requests.ApproveAsync(new PlatformCaller(approver.Id, Guid.NewGuid(), approver.Email, "Approver", approver.Role), started.RequestId!.Value, "go", PlatformRequestInfo.CommandLine, Ct);
        Assert.True(approved.Done, approved.Error);
        Assert.Equal(PlatformRequestStatuses.Applied, approved.Request!.Status);

        var after = (await fleet.Reads.RunAsync(run.Id, Ct))!;
        Assert.Equal(FleetRunStatuses.Completed, after.Status); // 1 failed of 3 finished = 33 % is under the 50 % limit
        Assert.Equal(2, after.Counts.Succeeded);
        Assert.Equal(1, after.Counts.Maintenance);
        var rows = (await fleet.Reads.RunTenantsAsync(run.Id, null, null, 100, Ct))!.Rows;
        var canaryRow = Assert.Single(rows, r => r.TenantCode == canary);
        Assert.True(canaryRow.IsCanary);
        Assert.Equal(1, canaryRow.BatchNo);
        Assert.Equal("209912310100", canaryRow.ToVersion);
        var badRow = Assert.Single(rows, r => r.TenantCode == bad);
        Assert.Equal(FleetTenantStatuses.Maintenance, badRow.Status);
        Assert.Equal(MigrationFailure.MigrationFailed, badRow.ErrorCode);
        Assert.Equal("V209912310100__kernel__s163a_fleet_probe.sql: SQLSTATE P0001 (ck_s163a_probe)", badRow.ErrorText);
        Assert.Contains(alerts.Seen, a => a.Kind == FleetAlert.TenantMaintenance && a.TenantCode == bad && a.Code == MigrationFailure.MigrationFailed);

        // The failed customer answers the fixed maintenance body; the others keep answering.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusOfAsync(bad));
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(good));
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(canary));

        // No customer value and no database message in the control plane (R-675).
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, """
                select (select count(*) from cp.platform_audit where details::text like '%ahmad%' or details::text like '%35202%')
                     + (select count(*) from cp.fleet_run_tenants where error_text like '%ahmad%' or error_text like '%35202%')
                     + (select count(*) from cp.tenant_databases where maintenance_reason like '%ahmad%' or maintenance_reason like '%35202%')
                """, Ct));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.maintenance_reason = $2",
                Ct, bad, $"fleet run {run.RunNo}: migration_failed"));
        }

        // Hold, then retry with the release corrected: the tenant is migrated and out of maintenance; a retry refuses a tenant that succeeded.
        Assert.True((await fleet.HoldAsync(fx.Admin, badRow.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.Equal("held", (await fleet.Reads.TenantAsync(badRow.Id, Ct))!.Resolution);
        var fixedRelease = await ReleaseFailingForAsync("209912310100");
        var retried = await Fleet(fixedRelease).RetryAsync(fx.Admin, badRow.Id, PlatformRequestInfo.CommandLine, Ct);
        Assert.True(retried.Done, retried.Error);
        var badAfter = (await fleet.Reads.TenantAsync(badRow.Id, Ct))!;
        Assert.Equal(FleetTenantStatuses.Succeeded, badAfter.Status);
        Assert.Equal(2, badAfter.Attempts);
        Assert.Null(badAfter.Resolution);
        Assert.Equal("ready", badAfter.DatabaseStatus);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(bad));
        Assert.Equal(FleetErrors.TenantState, (await fleet.RetryAsync(fx.Admin, badRow.Id, PlatformRequestInfo.CommandLine, Ct)).Error);

        // Planning the same release again finds nothing pending: no migration is applied twice (checksums).
        Assert.Equal(FleetErrors.NothingToMigrate, (await Fleet(fixedRelease).PlanAsync(fx.Admin, Plan([canary, bad, good]), PlatformRequestInfo.CommandLine, Ct)).Error);
    }

    [Fact]
    public async Task FR_KRN_TEN_11_a_failed_canary_stops_the_run_before_any_other_tenant_and_resume_waits_until_it_is_retried()
    {
        await AbortOpenRunsAsync();
        var (canary, other1, other2) = ("kc" + fx.Suffix, "ko" + fx.Suffix, "kp" + fx.Suffix);
        foreach (var code in new[] { canary, other1, other2 })
        {
            await fx.ProvisionAsync(code, Ct);
        }

        var alerts = new Alerts();
        var fleet = Fleet(await ReleaseFailingForAsync("209912310200", canary), alerts);
        var run = (await fleet.PlanAsync(fx.Admin, Plan([canary, other1, other2], [canary], limit: 100m), PlatformRequestInfo.CommandLine, Ct)).Run!;
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            // Skip the second person in this test (covered above): the run is set to start as an approved request would.
            await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set includes_production = false where id = $1", Ct, run.Id);
        }

        Assert.True((await fleet.StartAsync(fx.Admin, run.Id, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        var stopped = (await fleet.Reads.RunAsync(run.Id, Ct))!;
        Assert.Equal(FleetRunStatuses.Paused, stopped.Status);
        Assert.Equal(FleetStopReasons.CanaryFailed, stopped.StopReason);
        Assert.Equal(1, stopped.Counts.Maintenance);
        Assert.Equal(2, stopped.Counts.Pending); // no non-canary tenant was touched
        Assert.Contains(alerts.Seen, a => a.Kind == FleetAlert.RunStopped && a.Code == FleetStopReasons.CanaryFailed);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(other1));

        Assert.Equal(FleetErrors.CanaryFailed, (await fleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Error);
        var canaryRow = Assert.Single((await fleet.Reads.RunTenantsAsync(run.Id, FleetTenantStatuses.Maintenance, null, 10, Ct))!.Rows);
        var fixedFleet = Fleet(await ReleaseFailingForAsync("209912310200"));
        Assert.True((await fixedFleet.RetryAsync(fx.Admin, canaryRow.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.True((await fixedFleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        var done = (await fleet.Reads.RunAsync(run.Id, Ct))!;
        Assert.Equal(FleetRunStatuses.Completed, done.Status);
        Assert.Equal(3, done.Counts.Succeeded);
    }

    [Fact]
    public async Task FR_KRN_TEN_11_an_interrupted_run_resumes_from_its_checkpoints_without_applying_a_migration_twice_and_abort_skips_the_rest()
    {
        await AbortOpenRunsAsync();
        var codes = new[] { "ia" + fx.Suffix, "ib" + fx.Suffix, "ic" + fx.Suffix };
        foreach (var code in codes)
        {
            await fx.ProvisionAsync(code, Ct);
        }

        var fleet = Fleet(await ReleaseFailingForAsync("209912310300"));
        var run = (await fleet.PlanAsync(fx.Admin, Plan(codes, batch: 1), PlatformRequestInfo.CommandLine, Ct)).Run!;
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set includes_production = false where id = $1", Ct, run.Id);
        Assert.True((await fleet.StartAsync(fx.Admin, run.Id, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.Equal(FleetRunStatuses.Completed, (await fleet.Reads.RunAsync(run.Id, Ct))!.Status);
        var history = await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.migrate'", Ct);

        // The worker "died" after the first tenant: the second was claimed but never finished, the third not started, no heartbeat for 10 minutes.
        var rows = (await fleet.Reads.RunTenantsAsync(run.Id, null, null, 10, Ct))!.Rows;
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set status = 'running', finished_at = null, heartbeat_at = now() - interval '10 minutes' where id = $1", Ct, run.Id);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_run_tenants set status = 'running' where id = $1", Ct, rows[1].Id);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_run_tenants set status = 'pending', attempts = 0, to_version = null where id = $1", Ct, rows[2].Id);
        Assert.True((await fleet.Reads.RunAsync(run.Id, Ct))!.Interrupted);

        await using (var hold = await FleetClaim.TryAsync(fx.ConsoleOptions, run.Id, Ct))
        {
            Assert.NotNull(hold);
            Assert.Equal(FleetErrors.Busy, (await fleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Error); // one process per run
        }

        Assert.True((await fleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        var resumed = (await fleet.Reads.RunAsync(run.Id, Ct))!;
        Assert.Equal(FleetRunStatuses.Completed, resumed.Status);
        Assert.Equal(3, resumed.Counts.Succeeded);
        var again = (await fleet.Reads.RunTenantsAsync(run.Id, null, null, 10, Ct))!.Rows;
        Assert.Equal(1, again[0].Attempts);
        Assert.Equal(2, again[1].Attempts);
        Assert.All(again, r => Assert.Equal("209912310300", r.ToVersion));
        // Each re-run tenant recorded "0 applied": the probe file is in each database's history exactly once.
        foreach (var code in codes)
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from meta.schema_history where script_name = 'V209912310300__kernel__s163a_fleet_probe.sql'", Ct));
        }

        Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.migrate' and (details ->> 'applied')::int = 0", Ct) >= 2);
        Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.migrate'", Ct) >= history + 2);

        // Abort: a fresh plan's pending tenants are skipped and the run ends.
        var next = Fleet(await ReleaseFailingForAsync("209912310301"));
        var second = (await next.PlanAsync(fx.Admin, Plan(codes), PlatformRequestInfo.CommandLine, Ct)).Run!;
        Assert.Equal(FleetErrors.OpenRun, (await next.PlanAsync(fx.Admin, Plan(codes), PlatformRequestInfo.CommandLine, Ct)).Error); // one open run at a time
        Assert.True((await next.AbortAsync(fx.Admin, second.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        var aborted = (await next.Reads.RunAsync(second.Id, Ct))!;
        Assert.Equal(FleetRunStatuses.Aborted, aborted.Status);
        Assert.Equal(3, aborted.Counts.Skipped);
    }

    [Fact]
    public async Task FR_ADM_PLT_05_a_rollback_restores_the_pre_migration_backup_after_a_second_person_approves_and_keeps_the_tenant_in_maintenance()
    {
        await AbortOpenRunsAsync();
        var code = "fl" + fx.Suffix; // not "rb": the role pack test provisions "rb" in the same shard (S1.69c rebalance)
        await fx.ProvisionAsync(code, Ct);
        var folder = Directory.CreateDirectory(fx.TempFile("fleet-backups-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using (var own = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await OwnWork.AskedForAsync(own, Ct); // review point R-3771
        }

        var release = await ReleaseFailingForAsync("209912310400", code);
        var alerts = new Alerts();
        var fleet = Fleet(release, alerts, folder, key);
        var run = (await fleet.PlanAsync(fx.Admin, Plan([code], backup: true), PlatformRequestInfo.CommandLine, Ct)).Run!;
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set includes_production = false where id = $1", Ct, run.Id);
        Assert.True((await fleet.StartAsync(fx.Admin, run.Id, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        var row = Assert.Single((await fleet.Reads.RunTenantsAsync(run.Id, null, null, 10, Ct))!.Rows);
        Assert.Equal(FleetTenantStatuses.Maintenance, row.Status);
        Assert.True(row.HasBackup);
        var before = await fx.TenantAsync(code, Ct);

        // Changed data after the backup, then the rollback asked by one person and approved by another.
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await TenancyFixture.ExecAsync(owner, "create table meta.s163a_after_backup (id int)", Ct);
        }

        var asker = await PersonAsync(PlatformRoles.Provisioning);
        Assert.Equal(PlatformErrors.ReasonRequired, (await fleet.AskRollbackAsync(asker, row.Id, " ", PlatformRequestInfo.CommandLine, Ct)).Error);
        var asked = await fleet.AskRollbackAsync(asker, row.Id, "migration left it broken", PlatformRequestInfo.CommandLine, Ct);
        Assert.True(asked.Done, asked.Error);
        // Review M3: the request names the window of writes the restore loses, so the approver decides knowingly.
        Assert.NotNull(row.BackupTakenAt);
        Assert.NotNull(row.MaintenanceSince);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, """
            select count(*) from cp.platform_requests
            where id = $1 and payload -> 'lost' ->> 'backup_taken_at' is not null and payload -> 'lost' ->> 'maintenance_since' is not null
            """, Ct, asked.RequestId!.Value));
        Assert.Equal(PlatformRequestErrors.AlreadyOpen, (await fleet.AskRollbackAsync(asker, row.Id, "again", PlatformRequestInfo.CommandLine, Ct)).Error);
        var requests = new PlatformRequests(fx.ApiOptions, fx.Clock, null!, new TenantLifecycle(fx.ConsoleOptions, fx.Clock), new EntitlementApplier(fx.ConsoleOptions, fx.Secrets, fx.Clock, release), fleet);
        var applied = await requests.ApproveAsync(new PlatformCaller(fx.Admin.Id, Guid.NewGuid(), fx.Admin.Email, "Admin", fx.Admin.Role), asked.RequestId!.Value, null, PlatformRequestInfo.CommandLine, Ct);
        Assert.True(applied.Done, applied.Error);

        var rolled = (await fleet.Reads.TenantAsync(row.Id, Ct))!;
        Assert.Equal("rolled_back", rolled.Resolution);
        Assert.Equal(before.DatabaseName, rolled.ReplacedDatabase);
        var afterTenant = await fx.TenantAsync(code, Ct);
        Assert.StartsWith("erp_rb_" + code + "_", afterTenant.DatabaseName, StringComparison.Ordinal);
        await OwnWork.StandsInAsync(fx.AdminConnectionString, afterTenant.DatabaseName, Ct);
        Assert.Equal("maintenance", afterTenant.DatabaseStatus); // R-674: stays in maintenance
        await using (var restored = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct)) // the customer's own login works on the copy
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(restored, "select count(*) from pg_tables where schemaname = 'meta' and tablename = 's163a_after_backup'", Ct));
        }

        try
        {
            // A retry with the corrected release migrates the restored copy and takes the tenant out of maintenance.
            var fixedFleet = Fleet(await ReleaseFailingForAsync("209912310400"), null, folder, key);
            Assert.True((await fixedFleet.RetryAsync(fx.Admin, row.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
            Assert.Equal(FleetTenantStatuses.Succeeded, (await fleet.Reads.TenantAsync(row.Id, Ct))!.Status);
            Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(code));
        }
        finally
        {
            // The fixture drops the customer's own database names; the restored copy is this test's to remove.
            NpgsqlConnection.ClearAllPools();
            await using var server = new NpgsqlConnection(fx.AdminConnectionString);
            await server.OpenAsync(CancellationToken.None);
            await TenancyFixture.ExecAsync(server, $"drop database if exists \"{afterTenant.DatabaseName}\" with (force)", CancellationToken.None);
        }
    }

    [Fact]
    public async Task FR_KRN_TEN_11_maintenance_by_hand_waits_for_a_second_person_and_switches_the_customer_off_and_on()
    {
        var code = "mh" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var fleet = Fleet(fx.Migrations);
        var asker = await PersonAsync(PlatformRoles.Provisioning);
        var requests = new PlatformRequests(fx.ApiOptions, fx.Clock, null!, new TenantLifecycle(fx.ConsoleOptions, fx.Clock), new EntitlementApplier(fx.ConsoleOptions, fx.Secrets, fx.Clock, fx.Migrations), fleet);
        var admin = new PlatformCaller(fx.Admin.Id, Guid.NewGuid(), fx.Admin.Email, "Admin", fx.Admin.Role);

        Assert.Equal(PlatformErrors.TenantState, (await fleet.AskMaintenanceAsync(asker, code, false, "not in maintenance", PlatformRequestInfo.CommandLine, Ct)).Error);
        var on = await fleet.AskMaintenanceAsync(asker, code, true, "storage move", PlatformRequestInfo.CommandLine, Ct);
        Assert.True(on.Done, on.Error);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(code)); // nothing happens before the approval
        Assert.True((await requests.ApproveAsync(admin, on.RequestId!.Value, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        using (var client = fx.Client(TenancyFixture.HostOf(code), fx.Token(code)))
        using (var response = await client.GetAsync("/api/org/companies", Ct))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("errors.tenant.maintenance", JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("title").GetString());
            Assert.Equal(TimeSpan.FromMinutes(5), response.Headers.RetryAfter?.Delta);
        }

        var off = await fleet.AskMaintenanceAsync(asker, code, false, "done", PlatformRequestInfo.CommandLine, Ct);
        Assert.True((await requests.ApproveAsync(admin, off.RequestId!.Value, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(code));
        var tenant = await fx.TenantAsync(code, Ct);
        Assert.Equal("ready", tenant.DatabaseStatus);
    }

    [Fact]
    public async Task FR_ADM_PLT_05_the_dashboard_shows_versions_and_pending_modules_and_pages_by_cursor()
    {
        var codes = new[] { "da" + fx.Suffix, "db" + fx.Suffix };
        foreach (var code in codes)
        {
            await fx.ProvisionAsync(code, Ct);
        }

        var fleet = Fleet(await ReleaseFailingForAsync("209912310500"));
        var overview = await fleet.Reads.OverviewAsync(Ct);
        Assert.Equal("209912310500", overview.ReleaseVersion);
        Assert.True(overview.WithPending >= 2);
        var first = await fleet.Reads.DatabasesAsync("d", "pending", null, 1, Ct);
        Assert.Single(first.Rows);
        Assert.NotNull(first.Next);
        Assert.Contains("kernel", first.Rows[0].Pending);
        Assert.True(first.Rows[0].Modules.ContainsKey("kernel"));
        var second = await fleet.Reads.DatabasesAsync("d", "pending", first.Next, 1, Ct);
        Assert.NotEqual(first.Rows[0].TenantCode, Assert.Single(second.Rows).TenantCode);
        Assert.Empty((await Fleet(fx.Migrations).Reads.DatabasesAsync(codes[0], "pending", null, 10, Ct)).Rows); // the shipped release: nothing pending
    }

    /// <summary>A release file that waits for the test's advisory lock in the customer's own database before it creates its table (a rendezvous).</summary>
    private async Task<MigrationSet> ReleaseWaitingAsync(string version, long key)
    {
        var folder = Directory.CreateDirectory(fx.TempFile("fleet-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, $"V{version}__kernel__s163a_fleet_probe.sql"), $"""
            select pg_advisory_xact_lock({key});
            create table if not exists meta.s163a_fleet_probe_{version} (id int primary key);
            """, Ct);
        return MigrationSet.FromRoot(MigratedDatabases.Root, [folder]);
    }

    [Fact]
    public async Task FR_KRN_TEN_11_S163a_review_H1_a_release_whose_only_new_file_sorts_below_the_installed_maximum_is_pending_planned_and_migrated()
    {
        await AbortOpenRunsAsync();
        var code = "lo" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        // File names sort by slice, not by time: a later release may add a kernel file named below the highest one the database already ran.
        var low = "202611150002";
        Assert.True(string.CompareOrdinal(low, fx.Migrations.TenantScripts(["kernel"]).Max(x => x.Version)) < 0);
        var fleet = Fleet(await ReleaseFailingForAsync(low));

        var shown = Assert.Single((await fleet.Reads.DatabasesAsync(code, "pending", null, 10, Ct)).Rows);
        Assert.Contains("kernel", shown.Pending);
        var run = (await fleet.PlanAsync(fx.Admin, Plan([code]), PlatformRequestInfo.CommandLine, Ct)).Run;
        Assert.NotNull(run);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set includes_production = false where id = $1", Ct, run.Id);
        Assert.True((await fleet.StartAsync(fx.Admin, run.Id, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.Equal(FleetRunStatuses.Completed, (await fleet.Reads.RunAsync(run.Id, Ct))!.Status);
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, $"select count(*) from meta.schema_history where script_name = 'V{low}__kernel__s163a_fleet_probe.sql'", Ct));
        }

        // Now the set matches: nothing is pending and planning finds nothing to migrate.
        Assert.Empty((await fleet.Reads.DatabasesAsync(code, "pending", null, 10, Ct)).Rows);
        Assert.Equal(FleetErrors.NothingToMigrate, (await fleet.PlanAsync(fx.Admin, Plan([code]), PlatformRequestInfo.CommandLine, Ct)).Error);
    }

    [Fact]
    public async Task FR_KRN_TEN_11_S163a_review_M1_M2_N1_a_retry_keeps_the_customer_in_maintenance_until_it_succeeds_and_keeps_the_first_backup()
    {
        await AbortOpenRunsAsync();
        var code = "rk" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var folder = Directory.CreateDirectory(fx.TempFile("fleet-backups-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var version = "209912310600";
        var fleet = Fleet(await ReleaseFailingForAsync(version, code), null, folder, key);
        var run = (await fleet.PlanAsync(fx.Admin, Plan([code], backup: true), PlatformRequestInfo.CommandLine, Ct)).Run!;
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set includes_production = false where id = $1", Ct, run.Id);
        Assert.True((await fleet.StartAsync(fx.Admin, run.Id, null, PlatformRequestInfo.CommandLine, Ct)).Done);
        var row = Assert.Single((await fleet.Reads.RunTenantsAsync(run.Id, null, null, 10, Ct))!.Rows);
        Assert.Equal(FleetTenantStatuses.Maintenance, row.Status);
        var first = (await PlatformDb.ReadAsync(cp, null, "select backup_ref, backup_taken_at from cp.fleet_run_tenants where id = $1",
            r => (r.GetString(0), r.GetFieldValue<DateTimeOffset>(1)), Ct, row.Id)).Single();

        // The retry's migration waits for the test's lock in the customer's database: while it waits, the customer is still switched off.
        const long Gate = 0x53_31_36_33_4D_31; // "S163M1"
        await using var holder = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        await TenancyFixture.ExecAsync(holder, "select pg_advisory_lock($1)", Ct, Gate);
        var retry = Task.Run(async () => await Fleet(await ReleaseWaitingAsync(version, Gate), null, folder, key).RetryAsync(fx.Admin, row.Id, PlatformRequestInfo.CommandLine, Ct), Ct);
        while (await TenancyFixture.CountAsync(holder, """
            select count(*) from pg_locks where locktype = 'advisory' and not granted and database = (select oid from pg_database where datname = current_database())
            """, Ct) == 0)
        {
            Assert.False(retry.IsCompleted, retry.IsCompleted ? (await retry).Error : null);
            await Task.Delay(50, Ct);
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusOfAsync(code));
        Assert.Equal("maintenance", (await fx.TenantAsync(code, Ct)).DatabaseStatus);

        // Review N1: two people cannot switch maintenance off while the retry's migration is running.
        var asker = await PersonAsync(PlatformRoles.Provisioning);
        var off = await fleet.AskMaintenanceAsync(asker, code, false, "serve it again", PlatformRequestInfo.CommandLine, Ct);
        Assert.True(off.Done, off.Error);
        var requests = new PlatformRequests(fx.ApiOptions, fx.Clock, null!, new TenantLifecycle(fx.ConsoleOptions, fx.Clock), new EntitlementApplier(fx.ConsoleOptions, fx.Secrets, fx.Clock, fx.Migrations), fleet);
        var refused = await requests.ApproveAsync(new PlatformCaller(fx.Admin.Id, Guid.NewGuid(), fx.Admin.Email, "Admin", fx.Admin.Role), off.RequestId!.Value, null, PlatformRequestInfo.CommandLine, Ct);
        Assert.False(refused.Done);
        Assert.Equal(PlatformErrors.TenantState, refused.Error);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusOfAsync(code));

        await TenancyFixture.ExecAsync(holder, "select pg_advisory_unlock($1)", Ct, Gate);
        var retried = await retry;
        Assert.True(retried.Done, retried.Error);
        Assert.Equal(FleetTenantStatuses.Succeeded, (await fleet.Reads.TenantAsync(row.Id, Ct))!.Status);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(code));

        // The row still names the backup taken before the run touched the database; the retry took none of its own.
        var kept = (await PlatformDb.ReadAsync(cp, null, "select backup_ref, backup_taken_at from cp.fleet_run_tenants where id = $1",
            r => (r.GetString(0), r.GetFieldValue<DateTimeOffset>(1)), Ct, row.Id)).Single();
        Assert.Equal(first, kept);
        Assert.Single(Directory.GetFiles(folder, code + "-fleet*"));
    }

    [Fact]
    public async Task FR_KRN_TEN_11_S163a_review_M4_a_lost_claim_stops_its_work_and_a_live_run_is_not_resumed_beside_its_executor()
    {
        await AbortOpenRunsAsync();
        // The claim's connection is lost: its keeper cancels the work, and the run can be claimed again.
        var runId = Guid.CreateVersion7();
        var claim = await FleetClaim.TryAsync(fx.ConsoleOptions, runId, Ct);
        Assert.NotNull(claim);
        await using (claim)
        {
            using var lost = new CancellationTokenSource();
            var keep = claim.KeepAsync(() => fx.Clock.UtcNow, TimeSpan.FromMilliseconds(20), lost, Ct);
            await claim.BreakAsync();
            await keep;
            Assert.True(lost.IsCancellationRequested);
            await using var again = await FleetClaim.TryAsync(fx.ConsoleOptions, runId, Ct);
            Assert.NotNull(again);
        }

        // A run that is running with a fresh heartbeat has a live executor somewhere: a resume is refused even when this process could take the lock.
        var code = "lc" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var fleet = Fleet(await ReleaseFailingForAsync("209912310700"));
        var run = (await fleet.PlanAsync(fx.Admin, Plan([code]), PlatformRequestInfo.CommandLine, Ct)).Run!;
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set status = 'running', includes_production = false, heartbeat_at = $2 where id = $1", Ct, run.Id, fx.Clock.UtcNow);
        Assert.Equal(FleetErrors.Busy, (await fleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Error);
        await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set heartbeat_at = $2 where id = $1", Ct, run.Id, fx.Clock.UtcNow - FleetReads.InterruptedAfter - TimeSpan.FromMinutes(1));
        Assert.True((await fleet.ResumeAsync(fx.Admin, run.Id, PlatformRequestInfo.CommandLine, Ct)).Done);
        Assert.Equal(FleetRunStatuses.Completed, (await fleet.Reads.RunAsync(run.Id, Ct))!.Status);
    }
}
