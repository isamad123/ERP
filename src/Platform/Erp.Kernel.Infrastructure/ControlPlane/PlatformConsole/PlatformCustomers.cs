using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Itg;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// The customer list and detail pages of the vendor console (FR-ADM-PLT-01; slice S1.17b Build item 6). Reads the control plane only: the console
/// never shows a customer's business data. Licence state is worked out from the entitlement's end date and term on the UTC date (R-359), so it is
/// right even when the hourly licence loop has not run. Filtering, sorting and paging happen on the full list (a fleet is hundreds of rows).
/// Saved views are the person's own filters (<c>cp.platform_saved_views</c>); the export is recorded in the platform audit.
/// </summary>
public sealed class PlatformCustomers(ControlPlaneOptions options, IClock clock) : IPlatformCustomers
{
    private const int MaxViews = 50;

    private static readonly string[] ExportHeaders =
        ["code", "name", "status", "region", "cluster", "edition", "modules", "users", "storage_bytes", "licence_state", "version", "last_activity", "health"];

    public async Task<PlatformCustomerPage> ListAsync(PlatformCaller caller, PlatformCustomerQuery query, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(request);
        var rows = Apply(await AllAsync(null, cancellationToken).ConfigureAwait(false), query);
        var limit = Math.Clamp(query.Limit, 1, 200);
        var page = rows.Skip(Math.Max(0, query.Offset)).Take(limit).ToList();
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, "platform.customers.list", null, new { query.Search, query.Status, query.Region, query.Cluster, query.Edition, query.Module, query.LicenceState, query.Health, count = rows.Count },
            PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return new PlatformCustomerPage(page, rows.Count);
    }

    public async Task<PlatformCustomerDetail?> GetAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var row = (await AllAsync(code?.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (row is null)
        {
            return null;
        }

        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var facts = (await PlatformDb.ReadAsync(c, null, """
            select t.id, t.deployment_type, t.country_code, t.size_profile, d.last_restore_test_at
            from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production' where t.code = $1
            """, r => (Id: r.GetGuid(0), Deployment: r.GetString(1), Country: r.GetString(2), Size: r.GetString(3), Restore: r.IsDBNull(4) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(4)),
            cancellationToken, row.Code).ConfigureAwait(false)).First();
        var domains = await PlatformDb.ReadAsync(c, null, "select host from cp.tenant_domains where tenant_id = $1 and tenant_database_id is null order by is_primary desc, host", r => r.GetString(0), cancellationToken, facts.Id).ConfigureAwait(false);
        var claims = (await PlatformDb.ReadAsync(c, null, """
            select e.version, e.edition, e.effective_from, e.expires_at, e.status, e.claims::text from cp.entitlements e
            where e.tenant_id = $1 and e.status <> 'superseded' and (e.status <> 'scheduled' or e.effective_from <= $2) order by e.version desc limit 1
            """, r => (Version: r.GetInt32(0), Edition: r.GetString(1), From: r.GetFieldValue<DateOnly>(2), To: r.IsDBNull(3) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(3), Status: r.GetString(4), Claims: r.GetString(5)),
            cancellationToken, facts.Id, Today()).ConfigureAwait(false)).FirstOrDefault();
        JsonElement? entitlement = null;
        if (claims.Claims is not null)
        {
            using var doc = JsonDocument.Parse(claims.Claims);
            entitlement = JsonSerializer.SerializeToElement(new
            {
                version = claims.Version, edition = claims.Edition, effective_from = Day(claims.From), expires_at = claims.To is { } to ? Day(to) : null, status = claims.Status, claims = doc.RootElement.Clone(),
            });
        }

        var usage = (await PlatformDb.ReadAsync(c, null, """
            select distinct on (meter_key) meter_key, value from cp.usage_meters where tenant_id = $1 order by meter_key, period desc
            """, r => (Key: r.GetString(0), Value: r.GetInt64(1)), cancellationToken, facts.Id).ConfigureAwait(false)).ToDictionary(u => u.Key, u => u.Value, StringComparer.Ordinal);
        var open = await PlatformDb.ScalarAsync<string>(c, null, $"""
            select r.kind from cp.platform_requests r where r.tenant_id = $1 and {PlatformRequestStore.OpenSql("$2", "$3", "$4")} order by r.requested_at desc limit 1
            """, cancellationToken, facts.Id, clock.UtcNow, PlatformRequestRules.AgingApprovals.ToArray(), clock.UtcNow - PlatformRequestRules.Lifetime).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.customers.view", facts.Id, new { code = row.Code }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return new PlatformCustomerDetail(row, facts.Deployment, facts.Country, facts.Size, domains, entitlement, usage, facts.Restore, open);
    }

    public async Task<IReadOnlyList<PlatformEntitlementRow>> EntitlementsAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select e.version, e.edition, e.status, e.effective_from, e.expires_at, e.created_at, coalesce(u.email, '-'),
                   coalesce((select array_agg(m order by m) from jsonb_array_elements_text(e.claims -> 'modules') m), '{}'),
                   (select ru.email from cp.platform_requests r join cp.platform_users ru on ru.id = r.requested_by
                     where r.tenant_id = e.tenant_id and r.kind = 'entitlement_change' and r.status = 'applied' and (r.result ->> 'version')::int = e.version limit 1),
                   (select du.email from cp.platform_requests r join cp.platform_users du on du.id = r.decided_by
                     where r.tenant_id = e.tenant_id and r.kind = 'entitlement_change' and r.status = 'applied' and (r.result ->> 'version')::int = e.version limit 1)
            from cp.entitlements e join cp.tenants t on t.id = e.tenant_id left join cp.platform_users u on u.id = e.created_by
            where t.code = $1 order by e.version desc
            """, r => new PlatformEntitlementRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateOnly>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateOnly>(4), r.GetFieldValue<DateTimeOffset>(5),
                r.GetString(6), r.GetFieldValue<string[]>(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)), cancellationToken, code.Trim().ToLowerInvariant()).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlatformLicenceRow>> LicencesAsync(PlatformCaller caller, string? customer, string? status, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select t.code, t.deployment_type, e.version, e.licence_id, e.edition, e.status, e.effective_from, e.expires_at, e.signing_key_id, e.created_at,
                   r.licence_id is not null, r.reason, r.revoked_at
            from cp.entitlements e join cp.tenants t on t.id = e.tenant_id
            left join cp.licence_revocations r on r.licence_id = e.licence_id
            where ($1::text is null or t.code = $1) and ($2::text is null or e.status = $2)
            order by e.created_at desc, e.version desc limit $3
            """, r => new PlatformLicenceRow(r.GetString(0), r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.GetString(4), r.GetString(5), r.GetFieldValue<DateOnly>(6),
                r.IsDBNull(7) ? null : r.GetFieldValue<DateOnly>(7), r.GetString(8), r.GetFieldValue<DateTimeOffset>(9), r.GetBoolean(10), r.IsDBNull(11) ? null : r.GetString(11),
                r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12)), cancellationToken,
            string.IsNullOrWhiteSpace(customer) ? null : customer.Trim().ToLowerInvariant(), string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant(), Math.Clamp(limit, 1, 500)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlatformBackupRow>> BackupsAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select a.occurred_at, a.action, u.email, coalesce(a.outcome, 'success')
            from cp.platform_audit a join cp.tenants t on t.id = a.tenant_id left join cp.platform_users u on u.id = a.platform_user_id
            where t.code = $1 and a.action in ('tenant.backup', 'tenant.restore_test', 'platform.backup.start', 'platform.backup.failed')
            order by a.occurred_at desc, a.id desc limit 100
            """, r => new PlatformBackupRow(r.GetFieldValue<DateTimeOffset>(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)), cancellationToken, code.Trim().ToLowerInvariant()).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlatformMoveRow>> MovesAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select m.id, f.name, t.name, m.from_region_code, m.to_region_code, m.from_database, m.status, m.failure_code, m.started_at, m.finished_at, u.email
            from cp.tenant_moves m join cp.tenants c on c.id = m.tenant_id join cp.db_clusters f on f.id = m.from_cluster_id join cp.db_clusters t on t.id = m.to_cluster_id
            left join cp.platform_users u on u.id = m.started_by
            where c.code = $1 order by m.started_at desc limit 100
            """, r => new PlatformMoveRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
                r.GetFieldValue<DateTimeOffset>(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.IsDBNull(10) ? null : r.GetString(10)), cancellationToken, code.Trim().ToLowerInvariant()).ConfigureAwait(false);
    }

    public async Task<string> ExportCsvAsync(PlatformCaller caller, PlatformCustomerQuery query, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(request);
        var rows = Apply(await AllAsync(null, cancellationToken).ConfigureAwait(false), query);
        var cells = rows.Select(r => new[]
        {
            Text(r.Code), Text(r.Name), Text(r.Status), Text(r.Region), Text(r.Cluster), Text(r.Edition), Text(string.Join(' ', r.Modules)), Number(r.Users), Number(r.StorageBytes),
            Text(r.LicenceState), Text(r.Version), Text(r.LastActivity?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture)), Text(r.Health),
        }).ToList();
        var watermark = $"Platform customer list, exported by {caller.Email} on {clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}";
        await using var connection = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, caller.UserId, "platform.customers.export", null, new { rows = rows.Count, query.Search, query.Status, query.Region, query.Cluster, query.Edition, query.Module, query.LicenceState, query.Health },
            PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(ExportWriters.Csv(watermark, ExportHeaders, cells));
    }

    public async Task<IReadOnlyList<PlatformSavedView>> ViewsAsync(PlatformCaller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, "select id, name, filters::text from cp.platform_saved_views where platform_user_id = $1 order by name",
            r => new PlatformSavedView(r.GetGuid(0), r.GetString(1), JsonDocument.Parse(r.GetString(2)).RootElement.Clone()), cancellationToken, caller.UserId).ConfigureAwait(false);
    }

    public async Task<PlatformSavedView?> SaveViewAsync(PlatformCaller caller, string? name, JsonElement filters, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var title = name?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 80 || filters.ValueKind != JsonValueKind.Object || filters.GetRawText().Length > 4096)
        {
            return null;
        }

        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(c, tx, "select 1 from cp.platform_users where id = $1 for update", cancellationToken, caller.UserId).ConfigureAwait(false);
        var now = clock.UtcNow;
        var existing = await PlatformDb.ScalarAsync<Guid?>(c, tx, "select id from cp.platform_saved_views where platform_user_id = $1 and name = $2", cancellationToken, caller.UserId, title).ConfigureAwait(false);
        if (existing is null && await PlatformDb.ScalarAsync<long>(c, tx, "select count(*) from cp.platform_saved_views where platform_user_id = $1", cancellationToken, caller.UserId).ConfigureAwait(false) >= MaxViews)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var id = existing ?? Guid.CreateVersion7(now);
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.platform_saved_views (id, platform_user_id, name, filters, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $2, $5, $2)
            on conflict (platform_user_id, name) do update set filters = excluded.filters, updated_at = $5, updated_by = $2, row_version = cp.platform_saved_views.row_version + 1
            """, cancellationToken, id, caller.UserId, title, PlatformDb.Json.Of(filters), now).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformSavedView(id, title, filters);
    }

    public async Task<bool> DeleteViewAsync(PlatformCaller caller, Guid id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ExecuteAsync(c, null, "delete from cp.platform_saved_views where id = $1 and platform_user_id = $2", cancellationToken, id, caller.UserId).ConfigureAwait(false) == 1;
    }

    private DateOnly Today() => DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static ExportCell Text(string? value) => new(value ?? string.Empty, false);

    private static ExportCell Number(long? value) => new(value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, true);

    /// <summary>All customers (or the one with <paramref name="code"/>) with their derived licence state and health.</summary>
    private async Task<List<PlatformCustomerRow>> AllAsync(string? code, CancellationToken cancellationToken)
    {
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var today = Today();
        var raw = await PlatformDb.ReadAsync(c, null, """
            select t.code, t.name, t.status, t.region_code, cl.name, e.edition, e.expires_at, e.claims::text, d.schema_version, t.legal_hold, d.last_backup_at, d.status,
                   coalesce((select array_agg(m.module_id order by m.module_id) from cp.tenant_module_versions m where m.tenant_database_id = d.id), '{}'),
                   (select value from cp.usage_meters u where u.tenant_id = t.id and u.meter_key = 'active_users' order by period desc limit 1),
                   (select value from cp.usage_meters u where u.tenant_id = t.id and u.meter_key = 'storage_bytes' order by period desc limit 1),
                   (select max(as_of) from cp.usage_meters u where u.tenant_id = t.id)
            from cp.tenants t
            join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
            join cp.db_clusters cl on cl.id = d.db_cluster_id
            left join lateral (
                select x.edition, x.expires_at, x.claims from cp.entitlements x
                where x.tenant_id = t.id and x.status <> 'superseded' and (x.status <> 'scheduled' or x.effective_from <= $2)
                order by x.version desc limit 1) e on true
            where $1::text is null or t.code = $1
            order by t.code
            """, r => new
            {
                Code = r.GetString(0), Name = r.GetString(1), Status = r.GetString(2), Region = r.GetString(3), Cluster = r.GetString(4),
                Edition = r.IsDBNull(5) ? null : r.GetString(5), Expires = r.IsDBNull(6) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(6), Claims = r.IsDBNull(7) ? null : r.GetString(7),
                Version = r.IsDBNull(8) ? null : r.GetString(8), Hold = r.GetBoolean(9), Backup = r.IsDBNull(10) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(10), Database = r.GetString(11),
                Modules = r.GetFieldValue<string[]>(12), Users = r.IsDBNull(13) ? (long?)null : r.GetInt64(13), Storage = r.IsDBNull(14) ? (long?)null : r.GetInt64(14),
                Activity = r.IsDBNull(15) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(15),
            }, cancellationToken, code, today).ConfigureAwait(false);
        return [.. raw.Select(r =>
        {
            var licence = r.Claims is null ? null : LicenceStates.Decide(r.Expires, TermOf(r.Claims), today); // no entitlement installed: no licence state
            return new PlatformCustomerRow(r.Code, r.Name, r.Status, r.Region, r.Cluster, r.Edition, r.Modules, r.Users, r.Storage, licence ?? "none", r.Version, r.Activity,
                CustomerHealth.Decide(r.Status, r.Database, licence, r.Backup, now), r.Hold, r.Backup);
        })];
    }

    /// <summary>The licence term of an entitlement's claims; the product defaults when the contract gives none.</summary>
    internal static LicenceTerm TermOf(string? claimsJson)
    {
        if (claimsJson is null)
        {
            return LicenceTerm.Default;
        }

        using var doc = JsonDocument.Parse(claimsJson);
        if (!doc.RootElement.TryGetProperty("term", out var term) || term.ValueKind != JsonValueKind.Object)
        {
            return LicenceTerm.Default;
        }

        int Days(string name, int fallback) => term.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n >= 0 ? n : fallback;
        return new LicenceTerm(Days("warning_days", LicenceTerm.Default.WarningDays), Days("grace_days", LicenceTerm.Default.GraceDays), Days("read_only_days", LicenceTerm.Default.ReadOnlyDays), null);
    }

    internal static List<PlatformCustomerRow> Apply(IEnumerable<PlatformCustomerRow> rows, PlatformCustomerQuery query)
    {
        var search = query.Search?.Trim();
        var filtered = rows.Where(r =>
            (string.IsNullOrEmpty(search) || r.Code.Contains(search, StringComparison.OrdinalIgnoreCase) || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            && Match(query.Status, r.Status) && Match(query.Region, r.Region) && Match(query.Cluster, r.Cluster) && Match(query.Edition, r.Edition)
            && Match(query.LicenceState, r.LicenceState) && Match(query.Health, r.Health)
            && (string.IsNullOrEmpty(query.Module) || r.Modules.Contains(query.Module, StringComparer.Ordinal)));
        IOrderedEnumerable<PlatformCustomerRow> ordered = (query.Sort ?? "code") switch
        {
            "name" => Order(filtered, r => r.Name, query.Descending),
            "status" => Order(filtered, r => r.Status, query.Descending),
            "region" => Order(filtered, r => r.Region, query.Descending),
            "cluster" => Order(filtered, r => r.Cluster, query.Descending),
            "edition" => Order(filtered, r => r.Edition ?? string.Empty, query.Descending),
            "users" => Order(filtered, r => r.Users ?? -1, query.Descending),
            "storage" => Order(filtered, r => r.StorageBytes ?? -1, query.Descending),
            "licence" => Order(filtered, r => r.LicenceState, query.Descending),
            "version" => Order(filtered, r => r.Version ?? string.Empty, query.Descending),
            "activity" => Order(filtered, r => r.LastActivity ?? DateTimeOffset.MinValue, query.Descending),
            "health" => Order(filtered, r => r.Health, query.Descending),
            _ => Order(filtered, r => r.Code, query.Descending),
        };
        return [.. ordered.ThenBy(r => r.Code, StringComparer.Ordinal)];
    }

    private static bool Match(string? wanted, string? actual) => string.IsNullOrEmpty(wanted) || string.Equals(wanted, actual, StringComparison.Ordinal);

    private static IOrderedEnumerable<PlatformCustomerRow> Order<TKey>(IEnumerable<PlatformCustomerRow> rows, Func<PlatformCustomerRow, TKey> key, bool descending) =>
        descending ? rows.OrderByDescending(key) : rows.OrderBy(key);
}
