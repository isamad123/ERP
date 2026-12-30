using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

public sealed partial class FleetService
{
    /// <summary>
    /// Asks to put a customer's production database into maintenance, or out of it (R-676): a second platform person approves (request
    /// <c>tenant_maintenance</c>), and the change is made at the approval. Reason required.
    /// </summary>
    public async Task<FleetResult> AskMaintenanceAsync(PlatformActor actor, string tenantCode, bool on, string? reason, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var code = tenantCode?.Trim().ToLowerInvariant() ?? string.Empty;
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var target = (await PlatformDb.ReadAsync(c, null, """
            select t.id, d.id, d.status from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production' where t.code = $1
            """, r => ((Guid TenantId, Guid DatabaseId, string Status)?)(r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, code).ConfigureAwait(false)).FirstOrDefault();
        if (target is null)
        {
            return FleetResult.Missing;
        }

        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : on ? (target.Value.Status is "ready" ? null : PlatformErrors.TenantState)
            : (target.Value.Status is "maintenance" ? null : PlatformErrors.TenantState);
        Guid? requestId = null;
        if (error is null)
        {
            requestId = await AskAsync(actor, PlatformRequestKinds.TenantMaintenance, target.Value.TenantId, null, reason!.Trim(), new { tenant = code, database = target.Value.DatabaseId, on }, ct).ConfigureAwait(false);
            error = requestId is null ? PlatformRequestErrors.AlreadyOpen : null;
        }

        if (error is not null)
        {
            await AuditAsync(c, null, actor, "platform.fleet.maintenance.ask", target.Value.TenantId, new { tenant = code, on, error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        await AuditAsync(c, null, actor, "platform.fleet.maintenance.ask", target.Value.TenantId, new { tenant = code, on, request = requestId }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        return new FleetResult(true, RequestId: requestId);
    }

    /// <summary>Asks to restore a failed tenant's pre-migration backup (request <c>fleet_rollback</c>, R-674). The tenant must be in maintenance with a backup.</summary>
    public async Task<FleetResult> AskRollbackAsync(PlatformActor actor, Guid tenantRowId, string? reason, PlatformRequestInfo info, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var row = await _reads.TenantAsync(tenantRowId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return FleetResult.Missing;
        }

        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(c, row.TenantCode, ct).ConfigureAwait(false);
        var error = string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            : row.Status != FleetTenantStatuses.Maintenance || row.DatabaseStatus != "maintenance" || row.Resolution is "rolling_back" or "rolled_back" ? FleetErrors.TenantState
            : !row.HasBackup ? FleetErrors.NoBackup
            : !o.BackupConfigured ? PlatformErrors.BackupNotConfigured
            : null;

        // Review M3: the restore loses what the customer wrote after the backup's snapshot; the request names that window so the approver decides knowingly.
        var lost = new { backup_taken_at = row.BackupTakenAt, maintenance_since = row.MaintenanceSince, replaced_database_kept = true };
        Guid? requestId = null;
        if (error is null)
        {
            requestId = await AskAsync(actor, PlatformRequestKinds.FleetRollback, tenantId, tenantRowId, reason!.Trim(), new { row = tenantRowId, run = row.RunNo, tenant = row.TenantCode, lost }, ct).ConfigureAwait(false);
            error = requestId is null ? PlatformRequestErrors.AlreadyOpen : null;
        }

        if (error is not null)
        {
            await AuditAsync(c, null, actor, "platform.fleet.rollback.ask", tenantId, new { run = row.RunNo, tenant = row.TenantCode, error }, PlatformAudit.Refused, info, ct).ConfigureAwait(false);
            return FleetResult.Refused(error);
        }

        await AuditAsync(c, null, actor, "platform.fleet.rollback.ask", tenantId, new { run = row.RunNo, tenant = row.TenantCode, request = requestId, lost }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        return new FleetResult(true, Tenant: row, RequestId: requestId);
    }

    /// <summary>
    /// Puts a database into maintenance or takes it out (applied at the approval). Out of maintenance marks the open fleet rows of the database
    /// <c>released</c>: two people decided it may serve again (they no longer count as failed, <see cref="FleetRules.IsFailed"/>). It is refused while a
    /// fleet row of the database is running (review N1): a retry keeps the database in maintenance until its migration is done.
    /// </summary>
    private async Task<string?> SetMaintenanceAsync(PlatformActor actor, Guid databaseId, bool on, string reason, PlatformRequestInfo info, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        var text = reason.Length > 300 ? reason[..300] : reason;
        var moved = on
            ? await PlatformDb.ExecuteAsync(c, tx, """
                update cp.tenant_databases set status = 'maintenance', maintenance_reason = $2, maintenance_since = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1
                where id = $1 and status = 'ready'
                """, ct, databaseId, "operator: " + text, now, actor.Id).ConfigureAwait(false)
            : await PlatformDb.ExecuteAsync(c, tx, """
                update cp.tenant_databases set status = 'ready', maintenance_reason = null, maintenance_since = null, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where id = $1 and status = 'maintenance'
                  and not exists (select 1 from cp.fleet_run_tenants x where x.tenant_database_id = $1 and x.status = 'running')
                """, ct, databaseId, now, actor.Id).ConfigureAwait(false);
        if (moved == 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return PlatformErrors.TenantState;
        }

        if (!on)
        {
            await PlatformDb.ExecuteAsync(c, tx, """
                update cp.fleet_run_tenants set resolution = 'released', resolved_by = $2, resolved_at = $3, updated_at = $3, updated_by = $2, row_version = row_version + 1
                where tenant_database_id = $1 and status = 'maintenance' and (resolution is null or resolution in ('held', 'rollback_failed', 'rolled_back'))
                """, ct, databaseId, actor.Id, now).ConfigureAwait(false);
        }

        var tenantId = await PlatformDb.ScalarAsync<Guid>(c, tx, "select tenant_id from cp.tenant_databases where id = $1", ct, databaseId).ConfigureAwait(false);
        await AuditAsync(c, tx, actor, on ? "platform.fleet.maintenance.on" : "platform.fleet.maintenance.off", tenantId, new { database = databaseId, reason = text }, PlatformAudit.Success, info, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Marks the row <c>rolling_back</c> and launches the restore (R-674); the request is applied when the restore has started.</summary>
    private async Task<string?> StartRollbackAsync(PlatformActor actor, Guid rowId, CancellationToken ct)
    {
        if (!o.BackupConfigured)
        {
            return PlatformErrors.BackupNotConfigured;
        }

        await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
        {
            var now = o.Clock.UtcNow;
            if (await PlatformDb.ExecuteAsync(c, null, """
                update cp.fleet_run_tenants x set resolution = 'rolling_back', resolved_by = $2, resolved_at = $3, updated_at = $3, updated_by = $2, row_version = x.row_version + 1
                from cp.tenant_databases d
                where x.id = $1 and d.id = x.tenant_database_id and d.status = 'maintenance' and x.status = 'maintenance' and x.backup_ref is not null
                  and (x.resolution is null or x.resolution in ('held', 'rollback_failed'))
                """, ct, rowId, actor.Id, now).ConfigureAwait(false) == 0)
            {
                return FleetErrors.TenantState;
            }
        }

        await launch(token => RollbackAsync(actor, rowId, token)).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// R-674: restores the row's pre-migration backup into a new database, checks it table by table against the backup's manifest, gives the customer's
    /// logins their rights on it and switches the customer's database row to it. The customer stays in maintenance; the replaced database is kept and named
    /// on the row. A failure leaves the customer's database as it was (<c>rollback_failed</c>) and tells the on-call address.
    /// </summary>
    private async Task RollbackAsync(PlatformActor actor, Guid rowId, CancellationToken ct)
    {
        string code = "?";
        var runNo = 0;
        try
        {
            Guid databaseId;
            string backupRef;
            await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
            {
                (databaseId, backupRef, runNo) = (await PlatformDb.ReadAsync(c, null, """
                    select x.tenant_database_id, x.backup_ref, r.run_no from cp.fleet_run_tenants x join cp.fleet_runs r on r.id = x.fleet_run_id where x.id = $1
                    """, r => (r.GetGuid(0), r.GetString(1), r.GetInt32(2)), ct, rowId).ConfigureAwait(false)).Single();
            }

            if (backupRef != Path.GetFileName(backupRef) || backupRef.Length == 0)
            {
                throw new InvalidDataException("The backup reference is not a file name.");
            }

            ResolvedTenant tenant;
            ClusterInfo cluster;
            await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
            {
                tenant = await TenantDirectory.FindByDatabaseIdAsync(c, databaseId, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The customer database is no longer registered.");
                var clusterName = await PlatformDb.ScalarAsync<string>(c, null, "select cl.name from cp.db_clusters cl join cp.tenant_databases d on d.db_cluster_id = cl.id where d.id = $1", ct, databaseId).ConfigureAwait(false);
                cluster = await TenantProvisioner.ReadClusterAsync(c, null, clusterName!, ct).ConfigureAwait(false);
            }

            code = tenant.Code;
            var target = $"erp_rb_{tenant.Code}_{Stamp(o.Clock.UtcNow)}";
            var verification = await new TenantBackup(o.Customers, o.Secrets, o.Clock, o.PostgresBin)
                .RestoreAsync(actor, tenant.Code, Path.Combine(o.BackupFolder!, backupRef), target, BackupCipher.KeyFromSetting(o.BackupKey), ct).ConfigureAwait(false);
            if (!verification.Verified)
            {
                throw new InvalidDataException($"The restored copy differs from the backup in {verification.Differences.Count} table(s).");
            }

            IReadOnlyDictionary<string, ModuleFiles> versions;
            var admin = new ClusterAdministrator(o.Secrets);
            await using (var server = await admin.OpenServerAsync(cluster, ct).ConfigureAwait(false))
            {
                await ClusterAdministrator.GrantDatabaseAsync(server, target, tenant.Code, ct).ConfigureAwait(false);
            }

            await using (var restored = await admin.OpenCustomerAsync(cluster, target, tenant.AppSecretRef, ct).ConfigureAwait(false))
            {
                // The set of files the restored copy ran (review H1), so the dashboard and the next run see it as pending again.
                versions = ModuleFiles.Of(await PlatformDb.ReadAsync(restored, null, "select module_id, script_name, version from meta.schema_history", r => (r.GetString(0), r.GetString(1), r.GetString(2)), ct).ConfigureAwait(false));
            }

            await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
            await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                var now = o.Clock.UtcNow;
                var switched = await PlatformDb.ExecuteAsync(c, tx, """
                    update cp.tenant_databases set database_name = $2, schema_version = $3, maintenance_reason = $4, updated_at = $5, updated_by = $6, row_version = row_version + 1
                    where id = $1 and status = 'maintenance' and database_name = $7
                    """, ct, databaseId, target, versions.Count == 0 ? null : versions.Values.Select(v => v.Version).Max(StringComparer.Ordinal), $"fleet run {runNo}: rolled back", now, actor.Id, tenant.DatabaseName).ConfigureAwait(false);
                if (switched == 0)
                {
                    throw new InvalidOperationException("The customer database changed while it was being restored.");
                }

                foreach (var (module, files) in versions)
                {
                    await TenantProvisioner.RecordModuleAsync(c, tx, databaseId, module, files.Version, files.Count, files.Digest, now, actor.Id, ct).ConfigureAwait(false);
                }

                await PlatformDb.ExecuteAsync(c, tx, """
                    update cp.fleet_run_tenants set resolution = 'rolled_back', replaced_database = $2, resolved_by = $3, resolved_at = $4, updated_at = $4, updated_by = $3, row_version = row_version + 1
                    where id = $1
                    """, ct, rowId, tenant.DatabaseName, actor.Id, now).ConfigureAwait(false);
                await PlatformAudit.WriteAsync(c, tx, o.Clock, actor, "platform.fleet.rollback", tenant.TenantId,
                    new { run = runNo, tenant = tenant.Code, restored_into = target, replaced = tenant.DatabaseName, tables = verification.TablesCompared }, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (_, text) = MigrationFailure.Describe(ex);
            await using var c = await PlatformDb.OpenAsync(o.Customers, CancellationToken.None).ConfigureAwait(false);
            var now = o.Clock.UtcNow;
            await PlatformDb.ExecuteAsync(c, null, """
                update cp.fleet_run_tenants set resolution = 'rollback_failed', resolved_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and resolution = 'rolling_back'
                """, CancellationToken.None, rowId, now, actor.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, o.Clock, actor.Id, "platform.fleet.rollback", null, new { run = runNo, tenant = code, error = text }, PlatformAudit.Failed, null, null, CancellationToken.None).ConfigureAwait(false);
            await o.Alerts.NotifyAsync(new FleetAlert(FleetAlert.RollbackFailed, runNo, code, "rollback_failed"), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the request, or returns null when one of this kind is still waiting or approved for the tenant (or the row): asked and written under the customer's lock,
    /// so two people asking at once make one request (G31, A34).
    /// </summary>
    private async Task<Guid?> AskAsync(PlatformActor actor, string kind, Guid? tenantId, Guid? rowId, string reason, object payload, CancellationToken ct)
    {
        await using var r = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        await using var tx = await r.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (tenantId is { } customer)
        {
            await PlatformRequestStore.LockCustomerAsync(r, tx, customer, ct).ConfigureAwait(false);
        }

        var now = o.Clock.UtcNow;
        if (await PlatformDb.ScalarAsync<bool>(r, tx, """
            select exists (select 1 from cp.platform_requests
                           where kind = $1 and tenant_id is not distinct from $2 and ($3::text is null or payload ->> 'row' = $3)
                             and ((status = 'pending' and expires_at > $4) or status = 'approved'))
            """, ct, kind, tenantId, rowId?.ToString(), now).ConfigureAwait(false))
        {
            return null;
        }

        var id = await PlatformRequestStore.InsertAsync(r, tx, now, actor.Id, kind, tenantId, null, reason, payload, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return id;
    }
}
