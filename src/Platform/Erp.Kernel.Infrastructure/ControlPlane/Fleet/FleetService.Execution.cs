using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

public sealed partial class FleetService
{
    /// <summary>How often the executor writes its heartbeat (R-670).</summary>
    public static TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    private sealed record RunSettings(Guid Id, int RunNo, string Status, int MaxParallel, bool BackupFirst, bool ContinueOnCanaryFailure, decimal FailureLimitPercent);

    private sealed record TenantRow(Guid Id, Guid DatabaseId, int BatchNo, bool IsCanary, string Status, string? Resolution);

    /// <summary>
    /// Runs the run's batches in order while it is <c>running</c> (slice S1.63a Build item 1). Each tenant row is the checkpoint: a tenant left
    /// <c>running</c> by a crash is migrated again (idempotent by checksum, the customer's migration lock still applies). After each batch the stop
    /// rules decide (R-672): a stopped run is <c>paused</c> with its reason and the on-call address is told. Pause and abort take effect between tenants.
    /// </summary>
    public async Task ExecuteAsync(FleetClaim claim, PlatformActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(actor);
        await using (claim)
        {
            // Review M4: the heartbeat is written through the claim's own connection; when that connection is lost the lock went with it, so the
            // executor stops (at the next tenant) instead of working beside a second process that a resume may start.
            using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var beat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeat = claim.KeepAsync(() => o.Clock.UtcNow, HeartbeatInterval, lost, beat.Token);
            try
            {
                await RunBatchesAsync(claim, actor, lost.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lost.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // The claim was lost: the run stays running and shows as interrupted until a resume takes it again.
            }
            finally
            {
                await beat.CancelAsync().ConfigureAwait(false);
                try
                {
                    await heartbeat.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    private async Task RunBatchesAsync(FleetClaim claim, PlatformActor actor, CancellationToken ct)
    {
        try
        {
            await new FleetMigrator(o.Customers, o.Secrets, o.Clock, o.Migrations).EnsureEntitlementsReadableAsync(null, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The release cannot read a stored entitlement (S1.09b review finding 2): nothing is migrated.
            if (await SettingsAsync(claim.RunId, CancellationToken.None).ConfigureAwait(false) is { } stopped)
            {
                await StopAsync(stopped, "entitlement_check", actor, CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }

        while (!ct.IsCancellationRequested)
        {
            var run = await SettingsAsync(claim.RunId, ct).ConfigureAwait(false);
            if (run is null || run.Status != FleetRunStatuses.Running)
            {
                return;
            }

            var rows = await RowsAsync(claim.RunId, ct).ConfigureAwait(false);
            var open = rows.Where(r => r.Status is FleetTenantStatuses.Pending or FleetTenantStatuses.Running).ToList();
            if (open.Count == 0)
            {
                await CompleteAsync(run, actor, ct).ConfigureAwait(false);
                return;
            }

            var batch = open.Min(r => r.BatchNo);
            await Parallel.ForEachAsync(open.Where(r => r.BatchNo == batch), new ParallelOptions { MaxDegreeOfParallelism = run.MaxParallel, CancellationToken = ct }, async (row, token) =>
            {
                if (await StatusAsync(claim.RunId, token).ConfigureAwait(false) == FleetRunStatuses.Running)
                {
                    await ProcessAsync(run, row.Id, actor, retry: false, token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            if (await StatusAsync(claim.RunId, ct).ConfigureAwait(false) != FleetRunStatuses.Running)
            {
                return; // paused or aborted while the batch ran
            }

            var states = (await RowsAsync(claim.RunId, ct).ConfigureAwait(false)).Select(r => new FleetTenantState(r.BatchNo, r.IsCanary, r.Status, r.Resolution)).ToList();
            if (FleetRules.StopReason(states, run.ContinueOnCanaryFailure, run.FailureLimitPercent) is { } stop)
            {
                await StopAsync(run, stop, actor, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>Retries a tenant a run left in maintenance or failed (same migrations, idempotent by checksum). Holds the run's claim while it works.</summary>
    public async Task<FleetResult> RetryAsync(PlatformActor actor, Guid tenantRowId, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var row = await _reads.TenantAsync(tenantRowId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return FleetResult.Missing;
        }

        var run = await SettingsAsync(row.RunId, ct).ConfigureAwait(false);
        var error = row.Status is not (FleetTenantStatuses.Maintenance or FleetTenantStatuses.Failed) || row.Resolution == "rolling_back" ? FleetErrors.TenantState
            : run!.Status is FleetRunStatuses.Running or FleetRunStatuses.Planned or FleetRunStatuses.Approval ? FleetErrors.RunState
            : run.BackupFirst && !o.BackupConfigured ? PlatformErrors.BackupNotConfigured
            : null;
        FleetClaim? claim = null;
        if (error is null)
        {
            claim = await FleetClaim.TryAsync(o.Customers, row.RunId, ct).ConfigureAwait(false);
            error = claim is null ? FleetErrors.Busy : null;
        }

        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(c, row.TenantCode, ct).ConfigureAwait(false);
        if (error is not null || !await ClaimRowAsync(tenantRowId, [FleetTenantStatuses.Maintenance, FleetTenantStatuses.Failed], actor, ct).ConfigureAwait(false))
        {
            if (claim is not null)
            {
                await claim.DisposeAsync().ConfigureAwait(false);
            }

            error ??= FleetErrors.TenantState;
            await AuditAsync(c, null, actor, "platform.fleet.retry", tenantId, new { run = row.RunNo, tenant = row.TenantCode, error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        await AuditAsync(c, null, actor, "platform.fleet.retry", tenantId, new { run = row.RunNo, tenant = row.TenantCode, attempt = row.Attempts + 1 }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        await launch(async token =>
        {
            await using (claim!)
            {
                using var lost = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(token);
                var keep = claim!.KeepAsync(() => o.Clock.UtcNow, HeartbeatInterval, lost, beat.Token);
                try
                {
                    await ProcessClaimedAsync(run!, tenantRowId, actor, lost.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lost.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // Review M4: the claim was lost; the row stays running and the next retry or resume takes it again.
                }
                finally
                {
                    await beat.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await keep.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }).ConfigureAwait(false);
        return new FleetResult(true, Tenant: await _reads.TenantAsync(tenantRowId, CancellationToken.None).ConfigureAwait(false));
    }

    /// <summary>Keeps a tenant in maintenance on purpose (R-676); a retry is still allowed later.</summary>
    public async Task<FleetResult> HoldAsync(PlatformActor actor, Guid tenantRowId, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var row = await _reads.TenantAsync(tenantRowId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return FleetResult.Missing;
        }

        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        var moved = await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_run_tenants set resolution = 'held', resolved_by = $2, resolved_at = $3, updated_at = $3, updated_by = $2, row_version = row_version + 1
            where id = $1 and status = 'maintenance' and (resolution is null or resolution in ('held', 'rollback_failed'))
            """, ct, tenantRowId, actor.Id, now).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(c, row.TenantCode, ct).ConfigureAwait(false);
        await AuditAsync(c, null, actor, "platform.fleet.hold", tenantId, moved > 0 ? new { run = row.RunNo, tenant = row.TenantCode } : new { run = row.RunNo, tenant = row.TenantCode, error = FleetErrors.TenantState },
            moved > 0 ? PlatformAudit.Success : PlatformAudit.Refused, info, ct).ConfigureAwait(false);
        return moved > 0 ? new FleetResult(true, Tenant: await _reads.TenantAsync(tenantRowId, ct).ConfigureAwait(false)) : FleetResult.Refused(FleetErrors.TenantState);
    }

    private async Task ProcessClaimedAsync(RunSettings run, Guid rowId, PlatformActor actor, CancellationToken ct) =>
        await MigrateRowAsync(run, rowId, actor, ct).ConfigureAwait(false);

    /// <summary>One tenant of a run: the row is claimed (pending, or running left by a crash), then migrated.</summary>
    private async Task ProcessAsync(RunSettings run, Guid rowId, PlatformActor actor, bool retry, CancellationToken ct)
    {
        if (retry || await ClaimRowAsync(rowId, [FleetTenantStatuses.Pending, FleetTenantStatuses.Running], actor, ct).ConfigureAwait(false))
        {
            await MigrateRowAsync(run, rowId, actor, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> ClaimRowAsync(Guid rowId, string[] from, PlatformActor actor, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        return await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_run_tenants
            set status = 'running', attempts = attempts + 1, started_at = $3, finished_at = null, error_code = null, error_text = null,
                resolution = case when resolution in ('held', 'rollback_failed', 'rolled_back') then null else resolution end,
                updated_at = $3, updated_by = $4, row_version = row_version + 1
            where id = $1 and status = any($2) and resolution is distinct from 'rolling_back'
            """, ct, rowId, from, now, actor.Id).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Backup first when the run says so (a failed backup leaves the database untouched: the row is <c>failed</c>), then the existing migrator step for one
    /// customer (<see cref="FleetMigrator.MigrateOneAsync"/>): success clears maintenance; a failure puts the database into maintenance with the run's
    /// number and the error code as reason. The on-call address is told of every failure (R-678).
    /// </summary>
    private async Task MigrateRowAsync(RunSettings run, Guid rowId, PlatformActor actor, CancellationToken ct)
    {
        ResolvedTenant? tenant;
        string? fromVersion;
        bool hasBackup;
        await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
        {
            (var databaseId, hasBackup) = (await PlatformDb.ReadAsync(c, null, "select tenant_database_id, backup_ref is not null from cp.fleet_run_tenants where id = $1",
                r => (r.GetGuid(0), r.GetBoolean(1)), ct, rowId).ConfigureAwait(false)).Single();
            tenant = await TenantDirectory.FindByDatabaseIdAsync(c, databaseId, ct).ConfigureAwait(false);
            fromVersion = await PlatformDb.ScalarAsync<string>(c, null, "select schema_version from cp.tenant_databases where id = $1", ct, databaseId).ConfigureAwait(false);
        }

        if (tenant is null)
        {
            await FinishAsync(rowId, FleetTenantStatuses.Failed, fromVersion, null, MigrationFailure.Unreachable, "the customer database is no longer registered", null, null, actor, ct).ConfigureAwait(false);
            return;
        }

        // Review M2: the row's first backup is the one taken before the run touched the database; a retry (of a database that stayed in maintenance
        // since, review M1) keeps it, so a rollback restores the state before the release and never a half-migrated copy.
        string? backupRef = null;
        DateTimeOffset? backupAt = null;
        if (run.BackupFirst && !hasBackup)
        {
            var file = $"{tenant.Code}-fleet{run.RunNo}-{Stamp(o.Clock.UtcNow)}-{rowId.ToString("N")[..6]}.erpbak";
            try
            {
                Directory.CreateDirectory(o.BackupFolder!);
                var startedAt = o.Clock.UtcNow; // the snapshot is taken after this moment: what is written later is not in the backup (review M3)
                await new TenantBackup(o.Customers, o.Secrets, o.Clock, o.PostgresBin).BackupAsync(actor, tenant.Code, Path.Combine(o.BackupFolder!, file), BackupCipher.KeyFromSetting(o.BackupKey), ct).ConfigureAwait(false);
                (backupRef, backupAt) = (file, startedAt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var (_, text) = MigrationFailure.Describe(ex);
                await FinishAsync(rowId, FleetTenantStatuses.Failed, fromVersion, null, MigrationFailure.BackupFailed, text, null, null, actor, ct).ConfigureAwait(false);
                await o.Alerts.NotifyAsync(new FleetAlert(FleetAlert.TenantFailed, run.RunNo, tenant.Code, MigrationFailure.BackupFailed), CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }

        // S1.74a-r1 (FR-KRN-ENT-09, R-1258): a customer whose maintenance ended before this release is skipped, never put into maintenance.
        if (await Releases.ReleaseMaintenance.CheckAsync(o.Customers, tenant, Erp.Kernel.Domain.Entitlements.LicenceStates.Today(o.Clock.UtcNow, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(null)), ct)
                .ConfigureAwait(false) is { Blocked: true } blocked)
        {
            await FinishAsync(rowId, FleetTenantStatuses.Skipped, fromVersion, null, Releases.ReleaseMaintenance.Refusal,
                blocked.Unverified ? "the stored licence does not verify" : $"maintenance ended {blocked.MaintenanceExpiresAt:yyyy-MM-dd}, before release {blocked.ReleaseVersion}", backupRef, backupAt, actor, ct).ConfigureAwait(false);
            return;
        }

        var outcome = await new FleetMigrator(o.Customers, o.Secrets, o.Clock, o.Migrations).MigrateOneAsync(actor, tenant, $"fleet run {run.RunNo}", ct).ConfigureAwait(false);
        if (outcome.Succeeded)
        {
            await FinishAsync(rowId, FleetTenantStatuses.Succeeded, fromVersion, outcome.SchemaVersion, null, null, backupRef, backupAt, actor, ct).ConfigureAwait(false);
            return;
        }

        await FinishAsync(rowId, FleetTenantStatuses.Maintenance, fromVersion, null, outcome.ErrorCode, outcome.ErrorText, backupRef, backupAt, actor, CancellationToken.None).ConfigureAwait(false);
        await o.Alerts.NotifyAsync(new FleetAlert(FleetAlert.TenantMaintenance, run.RunNo, tenant.Code, outcome.ErrorCode), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FinishAsync(Guid rowId, string status, string? fromVersion, string? toVersion, string? errorCode, string? errorText, string? backupRef, DateTimeOffset? backupAt, PlatformActor actor, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_run_tenants
            set status = $2, finished_at = $3, from_version = coalesce(from_version, $4::text), to_version = $5::text, error_code = $6::text, error_text = $7::text,
                backup_ref = coalesce(backup_ref, $8::text), backup_taken_at = case when backup_ref is null then $10::timestamptz else backup_taken_at end,
                updated_at = $3, updated_by = $9, row_version = row_version + 1
            where id = $1
            """, ct, rowId, status, now, fromVersion, toVersion, errorCode, errorText, backupRef, actor.Id, backupAt).ConfigureAwait(false);
    }

    private async Task CompleteAsync(RunSettings run, PlatformActor actor, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        if (await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_runs set status = 'completed', finished_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'running'
            """, ct, run.Id, now, actor.Id).ConfigureAwait(false) > 0)
        {
            var counts = await PlatformDb.ReadAsync(c, null, "select status, count(*) from cp.fleet_run_tenants where fleet_run_id = $1 group by status", r => (r.GetString(0), r.GetInt64(1)), ct, run.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, o.Clock, actor, "platform.fleet.completed", null, new { run = run.RunNo, tenants = counts.ToDictionary(x => x.Item1, x => x.Item2) }, ct).ConfigureAwait(false);
        }
    }

    private async Task StopAsync(RunSettings run, string reason, PlatformActor actor, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        if (await PlatformDb.ExecuteAsync(c, null, """
            update cp.fleet_runs set status = 'paused', stop_reason = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1 and status = 'running'
            """, ct, run.Id, reason, o.Clock.UtcNow, actor.Id).ConfigureAwait(false) > 0)
        {
            await PlatformAudit.WriteAsync(c, null, o.Clock, actor, "platform.fleet.stopped", null, new { run = run.RunNo, reason }, ct).ConfigureAwait(false);
            await o.Alerts.NotifyAsync(new FleetAlert(FleetAlert.RunStopped, run.RunNo, null, reason), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<RunSettings?> SettingsAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        return (await PlatformDb.ReadAsync(c, null, """
            select id, run_no, status, max_parallel, backup_first, continue_on_canary_failure, failure_limit_percent from cp.fleet_runs where id = $1
            """, r => new RunSettings(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.GetBoolean(5), r.GetDecimal(6)), ct, runId).ConfigureAwait(false)).FirstOrDefault();
    }

    private async Task<string?> StatusAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        return await PlatformDb.ScalarAsync<string>(c, null, "select status from cp.fleet_runs where id = $1", ct, runId).ConfigureAwait(false);
    }

    private async Task<List<TenantRow>> RowsAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select id, tenant_database_id, batch_no, is_canary, status, resolution from cp.fleet_run_tenants where fleet_run_id = $1 order by batch_no
            """, r => new TenantRow(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetBoolean(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ct, runId).ConfigureAwait(false);
    }

    private static Task<Guid?> TenantIdAsync(NpgsqlConnection c, string code, CancellationToken ct) =>
        PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", ct, code);
}
