using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Packs;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// The tenant report (S1.74b, FR-ADM-PLT-06 and -08, R-1512, R-1513): for each production customer database, its size, the queue of job runs (counts and the age of the oldest
/// queued run) and the packs installed in it, written to the control plane. Only counts, sizes, pack ids and versions are read; no customer value leaves the database. It runs
/// in the API host's background (<c>cp.tenant_report</c>), by the console's refresh and by the operator command <c>tenant report-refresh</c>; the vendor console reads what it
/// recorded and never opens a customer database while answering a request.
/// </summary>
public sealed class TenantReports(ControlPlaneOptions options, ISecretStore secrets, IClock clock)
{
    private sealed record Target(Guid DatabaseId, string Code);

    public async Task<IReadOnlyList<PlatformTenantReportOutcome>> RefreshAsync(string? onlyCode, CancellationToken cancellationToken)
    {
        List<Target> targets;
        await using (var cp = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false))
        {
            targets = await PlatformDb.ReadAsync(cp, null, """
                select d.id, t.code from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
                where d.env_type = 'production' and d.status in ('ready', 'migrating') and t.status in ('active', 'suspended', 'offboarding') and ($1::text is null or t.code = $1)
                order by t.code
                """, r => new Target(r.GetGuid(0), r.GetString(1)), cancellationToken, string.IsNullOrWhiteSpace(onlyCode) ? null : onlyCode.Trim().ToLowerInvariant()).ConfigureAwait(false);
        }

        var outcomes = new List<PlatformTenantReportOutcome>();
        foreach (var target in targets)
        {
            try
            {
                outcomes.Add(await OneAsync(target, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                outcomes.Add(new PlatformTenantReportOutcome(target.Code, false, 0, e.GetType().Name));
            }
        }

        return outcomes;
    }

    private async Task<PlatformTenantReportOutcome> OneAsync(Target target, CancellationToken ct)
    {
        var now = clock.UtcNow;
        List<(string PackId, string Version, DateTimeOffset InstalledAt)> packs;
        long size;
        int queued, failed, held;
        DateTimeOffset? oldest;
        await using (var cp = await PlatformDb.OpenAsync(options, ct).ConfigureAwait(false))
        {
            var tenant = await TenantDirectory.FindByCodeAsync(cp, target.Code, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The customer is not registered.");
            await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, ct).ConfigureAwait(false);
            size = await Sql.ScalarAsync<long>(customer, null, "select pg_database_size(current_database())", ct).ConfigureAwait(false);
            queued = (int)await Sql.ScalarAsync<long>(customer, null, "select count(*) from job.runs where status = 'queued'", ct).ConfigureAwait(false);
            failed = (int)await Sql.ScalarAsync<long>(customer, null, "select count(*) from job.runs where status = 'failed' and finished_at > $1", ct, now.AddHours(-24)).ConfigureAwait(false);
            held = await Offboarding.PersonHolds.CountAsync(customer, ct).ConfigureAwait(false); // G19 (R-3375)
            oldest = (await PlatformDb.ReadAsync(customer, null, "select min(created_at) from job.runs where status = 'queued'", r => r.IsDBNull(0) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false)).Single();
            packs = await PlatformDb.ReadAsync(customer, null, "select pack_id, version, coalesce(upgraded_at, installed_at) from cfg.installed_packs where status = 'installed' order by pack_id",
                r => (r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2)), ct).ConfigureAwait(false);
        }

        await using var write = await PlatformDb.OpenAsync(options, ct).ConfigureAwait(false);
        await using var tx = await write.BeginTransactionAsync(ct).ConfigureAwait(false);
        await Sql.ExecuteAsync(write, tx, """
            update cp.tenant_databases set size_bytes = $2, jobs_queued = $3, jobs_failed_24h = $4, oldest_queued_at = $5, stats_at = $6, files_held = $7, updated_at = $6, row_version = row_version + 1 where id = $1
            """, ct, target.DatabaseId, size, queued, failed, oldest, now, held).ConfigureAwait(false);
        foreach (var (packId, version, installedAt) in packs)
        {
            await Sql.ExecuteAsync(write, tx, """
                insert into cp.tenant_pack_versions (id, tenant_database_id, pack_id, version, installed_at, reported_at, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $6, $7, $6, $7)
                on conflict (tenant_database_id, pack_id) do update set version = excluded.version, installed_at = excluded.installed_at, reported_at = excluded.reported_at,
                    updated_at = excluded.reported_at, row_version = cp.tenant_pack_versions.row_version + 1
                """, ct, Guid.CreateVersion7(now), target.DatabaseId, packId, version, installedAt, now, Guid.Empty).ConfigureAwait(false);
        }

        // A pack no longer installed has its row removed.
        await Sql.ExecuteAsync(write, tx, "delete from cp.tenant_pack_versions where tenant_database_id = $1 and reported_at < $2", ct, target.DatabaseId, now).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PlatformTenantReportOutcome(target.Code, true, packs.Count, null);
    }
}

/// <summary>The console's reads of what the tenant report recorded (S1.74b, R-1512, R-1513) and its on-demand refresh.</summary>
public sealed class PlatformCapacity(ControlPlaneOptions apiOptions, TenantReports reports, IClock clock) : IPlatformCapacity
{
    private const int DefaultTop = 10;

    public async Task<PlatformCapacityView> CapacityAsync(PlatformCaller caller, int slowMinutes, int top, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var now = clock.UtcNow;
        var slow = Math.Clamp(slowMinutes, 1, 24 * 60);
        var take = top <= 0 ? DefaultTop : Math.Min(top, 500);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var stats = await PlatformDb.ReadAsync(c, null, """
            select t.code, cl.name, cl.region_code, d.status, d.size_bytes, d.jobs_queued, d.jobs_failed_24h, d.oldest_queued_at, d.stats_at, cl.status, t.status
            from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id join cp.db_clusters cl on cl.id = d.db_cluster_id
            where d.env_type = 'production' and d.status <> 'retired' and t.status <> 'deleted' order by t.code
            """, r => (Row: new PlatformTenantStat(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : (int)Math.Max(0, (now - r.GetFieldValue<DateTimeOffset>(7)).TotalMinutes),
                r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8)), ClusterStatus: r.GetString(9)), cancellationToken).ConfigureAwait(false);
        var clusters = await PlatformDb.ReadAsync(c, null, "select name, region_code, status, max_databases from cp.db_clusters order by name",
            r => (Name: r.GetString(0), Region: r.GetString(1), Status: r.GetString(2), Max: r.GetInt32(3)), cancellationToken).ConfigureAwait(false);

        var rows = stats.Select(s => s.Row).ToList();
        var capacity = clusters.Select(cl =>
        {
            var own = rows.Where(r => r.Cluster == cl.Name).ToList();
            return new PlatformClusterCapacity(cl.Name, cl.Region, cl.Status, own.Count, cl.Max, own.Sum(r => r.SizeBytes ?? 0), own.Sum(r => r.JobsQueued ?? 0), own.Sum(r => r.JobsFailed24h ?? 0));
        }).ToList();
        var largest = rows.Where(r => r.SizeBytes is not null).OrderByDescending(r => r.SizeBytes).ThenBy(r => r.Customer, StringComparer.Ordinal).Take(take).ToList();
        var slowRows = rows.Where(r => r.OldestQueuedMinutes >= slow || r.JobsFailed24h > 0).OrderByDescending(r => r.OldestQueuedMinutes ?? 0)
            .ThenByDescending(r => r.JobsFailed24h ?? 0).ThenBy(r => r.Customer, StringComparer.Ordinal).Take(take).ToList();

        // Move planning: customers on a cluster that is full or draining, or at 80% of its databases, largest first, with the active clusters of the region that have room.
        var movers = new List<PlatformMoveCandidate>();
        foreach (var cl in capacity.Where(cl => cl.Status is "full" or "draining" || (cl.MaxDatabases > 0 && cl.Databases * 10 >= cl.MaxDatabases * 8)))
        {
            var targets = capacity.Where(t => t.Name != cl.Name && t.Status == "active" && t.Region == cl.Region && t.Databases < t.MaxDatabases).Select(t => t.Name).ToList();
            movers.AddRange(rows.Where(r => r.Cluster == cl.Name).OrderByDescending(r => r.SizeBytes ?? 0).Take(take)
                .Select(r => new PlatformMoveCandidate(r.Customer, cl.Name, cl.Status is "full" or "draining" ? "cluster_" + cl.Status : "cluster_nearly_full", r.SizeBytes, targets)));
        }

        var alerts = new List<PlatformCapacityAlert>();
        alerts.AddRange(capacity.Where(cl => cl.MaxDatabases > 0 && cl.Databases * 10 >= cl.MaxDatabases * 9).Select(cl => new PlatformCapacityAlert("cluster_nearly_full", cl.Name, cl.Databases)));
        alerts.AddRange(rows.Where(r => r.Status == "maintenance").Select(r => new PlatformCapacityAlert("database_in_maintenance", r.Customer, 1)));
        alerts.AddRange(rows.Where(r => r.OldestQueuedMinutes >= slow).Select(r => new PlatformCapacityAlert("queue_backlog", r.Customer, r.JobsQueued ?? 0)));
        alerts.AddRange(rows.Where(r => r.JobsFailed24h > 0).Select(r => new PlatformCapacityAlert("jobs_failed", r.Customer, r.JobsFailed24h ?? 0)));
        alerts.AddRange(rows.Where(r => r.MeasuredAt is { } at && now - at > TimeSpan.FromHours(3)).Select(r => new PlatformCapacityAlert("figures_stale", r.Customer, 1)));
        return new PlatformCapacityView(rows.Max(r => r.MeasuredAt), rows.Count(r => r.MeasuredAt is null), capacity, largest, slowRows, movers, alerts);
    }

    public async Task<IReadOnlyList<PlatformPackRow>> PacksAsync(PlatformCaller caller, string? packId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var catalogue = await PlatformDb.ReadAsync(c, null, """
            select pack_id, kind, version, compatible_from, released_at from cp.pack_catalog where ($1::text is null or pack_id = $1) order by pack_id, released_at
            """, r => (PackId: r.GetString(0), Kind: r.GetString(1), Version: r.GetString(2), CompatibleFrom: r.GetString(3), ReleasedAt: r.GetFieldValue<DateTimeOffset>(4)), cancellationToken,
            string.IsNullOrWhiteSpace(packId) ? null : packId.Trim()).ConfigureAwait(false);
        var running = await PlatformDb.ReadAsync(c, null, """
            select v.pack_id, v.version, t.code from cp.tenant_pack_versions v join cp.tenant_databases d on d.id = v.tenant_database_id join cp.tenants t on t.id = d.tenant_id
            where d.env_type = 'production' and d.status <> 'retired' and ($1::text is null or v.pack_id = $1) order by t.code
            """, r => (PackId: r.GetString(0), Version: r.GetString(1), Customer: r.GetString(2)), cancellationToken, string.IsNullOrWhiteSpace(packId) ? null : packId.Trim()).ConfigureAwait(false);

        var ids = catalogue.Select(p => p.PackId).Union(running.Select(r => r.PackId), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return [.. ids.Select(id =>
        {
            var published = catalogue.Where(p => p.PackId == id).ToList();
            var versions = published.Select(p => p.Version).Union(running.Where(r => r.PackId == id).Select(r => r.Version), StringComparer.Ordinal).ToList();
            versions.Sort((a, b) => PackVersions.Compare(b, a));
            var rows = versions.Select(v => new PlatformPackVersionRow(v, published.Where(p => p.Version == v).Select(p => (DateTimeOffset?)p.ReleasedAt).FirstOrDefault(),
                published.FirstOrDefault(p => p.Version == v).CompatibleFrom, published.Any(p => p.Version == v), [.. running.Where(r => r.PackId == id && r.Version == v).Select(r => r.Customer)])).ToList();
            return new PlatformPackRow(id, published.Count > 0 ? published[0].Kind : "unknown", versions.Count > 0 ? versions[0] : string.Empty, running.Where(r => r.PackId == id).Select(r => r.Customer).Distinct(StringComparer.Ordinal).Count(), rows);
        })];
    }

    public Task<IReadOnlyList<PlatformTenantReportOutcome>> RefreshAsync(PlatformCaller caller, string? customer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return reports.RefreshAsync(customer, cancellationToken);
    }
}
