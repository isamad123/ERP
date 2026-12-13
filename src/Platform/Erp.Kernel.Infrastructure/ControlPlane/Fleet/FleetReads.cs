using System.Globalization;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Fleet;

/// <summary>
/// What the fleet dashboard reads (FR-ADM-PLT-05; slice S1.63a, R-680): module versions per customer database against the release's shipped migration
/// versions (no customer database is opened), runs and their tenants paged by cursor (at most 100 per page), tenants now in maintenance. Uses the login
/// that reads requests (the API host's sign-in login has select on the fleet tables).
/// </summary>
public sealed class FleetReads(FleetOptions o)
{
    /// <summary>A running run without a heartbeat for this long is shown as interrupted (R-670).</summary>
    public static readonly TimeSpan InterruptedAfter = TimeSpan.FromMinutes(5);

    public const int MaxPage = 100;

    /// <summary>
    /// The migration files this release ships for each module (kernel always), as sets (review H1). Empty when the host has no migrations folder
    /// (<c>Migrations:Root</c> not set): the dashboard then shows versions without "pending", and planning refuses (nothing to migrate).
    /// </summary>
    public static IReadOnlyDictionary<string, ModuleFiles> ReleaseModules(MigrationSet migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        try
        {
            return ModuleFiles.Of(migrations.TenantScripts(migrations.Modules));
        }
        catch (DirectoryNotFoundException)
        {
            return new Dictionary<string, ModuleFiles>(StringComparer.Ordinal);
        }
    }

    public static string ReleaseVersion(IReadOnlyDictionary<string, ModuleFiles> modules) =>
        modules.Count == 0 ? "-" : modules.Values.Select(m => m.Version).Max(StringComparer.Ordinal)!;

    /// <summary>The release as the three array parameters of <see cref="PendingPredicate"/>.</summary>
    internal static (string[] Modules, int[] Counts, string[] Digests) Parameters(IReadOnlyDictionary<string, ModuleFiles> release) =>
        ([.. release.Keys], [.. release.Values.Select(m => m.Count)], [.. release.Values.Select(m => m.Digest)]);

    /// <summary>
    /// SQL that is true when the database <c>d</c> has an installed module that has not run every file of the release (<see cref="ModuleFiles.Pending"/>),
    /// or no versions recorded at all. The set of files decides, never the highest name: names sort by slice, not by time (review H1).
    /// </summary>
    internal static string PendingPredicate(string modules, string counts, string digests) => ModuleFiles.PendingSql(modules, counts, digests);

    private const string RunSelect = """
        select r.id, r.run_no, r.status, r.stop_reason, r.target_version, r.failure_limit_percent, r.max_parallel, r.backup_first, r.continue_on_canary_failure,
               r.includes_production, coalesce(jsonb_array_length(r.plan -> 'batches'), 0), r.request_id, q.status, q.expires_at, u.email, r.created_at, r.started_at,
               r.finished_at, r.heartbeat_at, k.total, k.pending, k.running, k.succeeded, k.failed, k.maintenance, k.skipped
        from cp.fleet_runs r
        left join cp.platform_requests q on q.id = r.request_id
        left join cp.platform_users u on u.id = r.created_by
        cross join lateral (
            select count(*)::int as total, count(*) filter (where x.status = 'pending')::int as pending, count(*) filter (where x.status = 'running')::int as running,
                   count(*) filter (where x.status = 'succeeded')::int as succeeded, count(*) filter (where x.status = 'failed')::int as failed,
                   count(*) filter (where x.status = 'maintenance')::int as maintenance, count(*) filter (where x.status = 'skipped')::int as skipped
            from cp.fleet_run_tenants x where x.fleet_run_id = r.id) k
        """;

    private const string TenantSelect = """
        select x.id, x.fleet_run_id, r.run_no, t.code, d.env_type, x.batch_no, x.is_canary, x.status, x.attempts, x.started_at, x.finished_at, x.from_version, x.to_version,
               x.error_code, x.error_text, x.backup_ref is not null, x.resolution, x.resolved_at, x.replaced_database, d.status, x.backup_taken_at, d.maintenance_since
        from cp.fleet_run_tenants x
        join cp.fleet_runs r on r.id = x.fleet_run_id
        join cp.tenant_databases d on d.id = x.tenant_database_id
        join cp.tenants t on t.id = d.tenant_id
        """;

    public async Task<FleetOverview> OverviewAsync(CancellationToken ct)
    {
        var release = ReleaseModules(o.Migrations);
        var (modules, files, digests) = Parameters(release);
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        var counts = (await PlatformDb.ReadAsync(c, null, $"""
            select count(*)::int, count(*) filter (where {PendingPredicate("$1", "$2", "$3")})::int, count(*) filter (where d.status = 'maintenance')::int
            from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
            where t.status not in ('deleted') and d.status <> 'retired'
            """, r => (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)), ct, modules, files, digests).ConfigureAwait(false)).Single();
        var open = (await PlatformDb.ReadAsync(c, null, RunSelect + " where r.status in ('planned', 'approval', 'running', 'paused') order by r.run_no desc limit 1", Run, ct).ConfigureAwait(false)).FirstOrDefault();
        return new FleetOverview(ReleaseVersion(release), release.ToDictionary(m => m.Key, m => m.Value.Version, StringComparer.Ordinal), counts.Item1, counts.Item2, counts.Item3, open);
    }

    public async Task<FleetDatabasePage> DatabasesAsync(string? search, string? filter, string? after, int limit, CancellationToken ct)
    {
        var release = ReleaseModules(o.Migrations);
        var (modules, files, digests) = Parameters(release);
        var take = Math.Clamp(limit, 1, MaxPage);
        var (afterCode, afterEnv) = after?.Split('|') is [var code, var env] ? (code, env) : (null, null);
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(c, null, $"""
            select t.code, t.name, d.env_type, t.status, d.status, coalesce(d.is_canary, false), d.schema_version, d.maintenance_reason, d.maintenance_since,
                   coalesce((select jsonb_object_agg(m.module_id, jsonb_build_object('V', m.installed_version, 'N', m.files_count, 'D', m.files_digest))
                             from cp.tenant_module_versions m where m.tenant_database_id = d.id), jsonb_build_object())::text
            from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
            where t.status <> 'deleted' and d.status <> 'retired'
              and ($1::text is null or (t.code, d.env_type) > ($1, $2::text))
              and ($3::text is null or t.code like '%' || $3 || '%' or lower(t.name) like '%' || $3 || '%')
              and ($4::text is null or ($4 = 'maintenance' and d.status = 'maintenance') or ($4 = 'pending' and {PendingPredicate("$5", "$6", "$7")}))
            order by t.code, d.env_type
            limit $8
            """, r =>
            {
                var installed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, InstalledModule>>(r.GetString(9)) ?? [];
                var pending = release.Where(m => installed.TryGetValue(m.Key, out var i) ? ModuleFiles.Pending(m.Value, i.N, i.D) : installed.Count == 0)
                    .Select(m => m.Key).Order(StringComparer.Ordinal).ToList();
                return new FleetDatabaseRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8),
                    installed.ToDictionary(i => i.Key, i => i.Value.V, StringComparer.Ordinal), pending);
            }, ct, afterCode, afterEnv, q, filter is "pending" or "maintenance" ? filter : null, modules, files, digests, take + 1).ConfigureAwait(false);
        var more = rows.Count > take;
        var page = rows.Take(take).ToList();
        return new FleetDatabasePage(page, more ? $"{page[^1].TenantCode}|{page[^1].EnvType}" : null);
    }

    public async Task<FleetRunPage> RunsAsync(string? before, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, MaxPage);
        var beforeNo = int.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(c, null, RunSelect + " where ($1::int is null or r.run_no < $1) order by r.run_no desc limit $2", Run, ct, beforeNo, take + 1).ConfigureAwait(false);
        var page = rows.Take(take).ToList();
        return new FleetRunPage(page, rows.Count > take ? page[^1].RunNo.ToString(CultureInfo.InvariantCulture) : null);
    }

    public async Task<FleetRunRow?> RunAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        return (await PlatformDb.ReadAsync(c, null, RunSelect + " where r.id = $1", Run, ct, runId).ConfigureAwait(false)).FirstOrDefault();
    }

    public async Task<FleetTenantPage?> RunTenantsAsync(Guid runId, string? status, string? after, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, MaxPage);
        var parts = after?.Split('|');
        var (batch, code, env) = parts is [var b, var cd, var e] && int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var bn) ? ((int?)bn, cd, e) : (null, null, null);
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        if (!await PlatformDb.ScalarAsync<bool>(c, null, "select exists (select 1 from cp.fleet_runs where id = $1)", ct, runId).ConfigureAwait(false))
        {
            return null;
        }

        var rows = await PlatformDb.ReadAsync(c, null, TenantSelect + """

            where x.fleet_run_id = $1 and ($2::text is null or x.status = $2)
              and ($3::int is null or (x.batch_no, t.code, d.env_type) > ($3, $4::text, $5::text))
            order by x.batch_no, t.code, d.env_type
            limit $6
            """, Tenant, ct, runId, string.IsNullOrWhiteSpace(status) ? null : status, batch, code, env, take + 1).ConfigureAwait(false);
        var page = rows.Take(take).ToList();
        return new FleetTenantPage(page, rows.Count > take ? $"{page[^1].BatchNo}|{page[^1].TenantCode}|{page[^1].EnvType}" : null);
    }

    public async Task<FleetTenantRow?> TenantAsync(Guid rowId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        return (await PlatformDb.ReadAsync(c, null, TenantSelect + " where x.id = $1", Tenant, ct, rowId).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>The latest fleet row of every database now in maintenance through a run.</summary>
    public async Task<IReadOnlyList<FleetTenantRow>> InMaintenanceAsync(CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, TenantSelect + """

            where x.status = 'maintenance' and d.status = 'maintenance'
              and x.id = (select y.id from cp.fleet_run_tenants y where y.tenant_database_id = x.tenant_database_id order by y.created_at desc, y.id desc limit 1)
            order by x.finished_at desc nulls last
            limit 200
            """, Tenant, ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyCollection<FleetTenantState>> StatesAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Requests, ct).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, "select batch_no, is_canary, status, resolution from cp.fleet_run_tenants where fleet_run_id = $1",
            r => new FleetTenantState(r.GetInt32(0), r.GetBoolean(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)), ct, runId).ConfigureAwait(false);
    }

    private sealed record InstalledModule(string V, int? N, string? D);

    private FleetRunRow Run(NpgsqlDataReader r)
    {
        var now = o.Clock.UtcNow;
        var status = r.GetString(2);
        var requestStatus = r.IsDBNull(12) ? null : r.GetString(12);
        if (requestStatus == PlatformRequestStatuses.Pending && !r.IsDBNull(13) && now >= r.GetFieldValue<DateTimeOffset>(13))
        {
            requestStatus = PlatformRequestStatuses.Expired;
        }

        DateTimeOffset? heartbeat = r.IsDBNull(18) ? null : r.GetFieldValue<DateTimeOffset>(18);
        return new FleetRunRow(r.GetGuid(0), r.GetInt32(1), status, r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetDecimal(5), r.GetInt32(6), r.GetBoolean(7), r.GetBoolean(8),
            r.GetBoolean(9), r.GetInt32(10), new FleetCounts(r.GetInt32(19), r.GetInt32(20), r.GetInt32(21), r.GetInt32(22), r.GetInt32(23), r.GetInt32(24), r.GetInt32(25)),
            r.IsDBNull(11) ? null : r.GetGuid(11), requestStatus, r.IsDBNull(14) ? null : r.GetString(14), r.GetFieldValue<DateTimeOffset>(15),
            r.IsDBNull(16) ? null : r.GetFieldValue<DateTimeOffset>(16), r.IsDBNull(17) ? null : r.GetFieldValue<DateTimeOffset>(17), heartbeat,
            status == FleetRunStatuses.Running && (heartbeat is null || now - heartbeat.Value > InterruptedAfter));
    }

    private static FleetTenantRow Tenant(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetBoolean(6), r.GetString(7), r.GetInt32(8),
        r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10), r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14), r.GetBoolean(15),
        r.IsDBNull(16) ? null : r.GetString(16), r.IsDBNull(17) ? null : r.GetFieldValue<DateTimeOffset>(17), r.IsDBNull(18) ? null : r.GetString(18), r.GetString(19))
    {
        BackupTakenAt = r.IsDBNull(20) ? null : r.GetFieldValue<DateTimeOffset>(20),
        MaintenanceSince = r.IsDBNull(21) ? null : r.GetFieldValue<DateTimeOffset>(21),
    };
}
