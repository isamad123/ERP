using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.ReportSchedules;

/// <summary>
/// Report schedule administration (slice S1.74b2, FR-ADM-OPS-10, R-1523, R-1595 to R-1599). A schedule is a definition of an export (type, filter, columns, format), its recipients and its times.
/// At each run the delivery job makes one export per recipient as that recipient (<see cref="ReportDeliveryJob"/>), so scope and field security are each person's own and an export file stays
/// downloadable only by the person it was made for. A definition that needs a reason, holds a sensitive field class or needs a second person's approval is refused when it is saved.
/// Whoever manages schedules without the right to read them all (<c>itg.report_schedules.read</c>, the tenant administrator) reaches those of reports they may read themselves, and their own (G35, R-3947).
/// </summary>
public sealed class ReportScheduleService(
    ITenantConnectionProvider tenant,
    IClock clock,
    ICurrentActor actor,
    IAuditContext audit,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IExportService exports,
    IEnumerable<IExportRowReader> readers) : IReportScheduleService
{
    /// <summary>The right to read every schedule of a company (the generated reads ask it too).</summary>
    private const string ReadAll = "itg.report_schedules.read";

    private const string Select = """
        select s.id, s.name, s.source, s.format, s.status, s.created_by, u.display_name, s.company_id, s.recipients, s.frequency, s.run_time, s.time_zone, s.weekday, s.month_day,
               s.next_run_at, s.last_run_at, s.consecutive_failures, s.paused_reason, s.created_at,
               (select count(*) from itg.report_schedule_runs r where r.schedule_id = s.id and r.status = 'failed' and r.due_at > $1 - interval '30 days'),
               s.definition::text, s.row_version
        from itg.report_schedules s left join iam.users u on u.id = s.created_by
        """;

    public async Task<IReadOnlyList<ReportScheduleView>> ListAsync(string? status, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await Access.ApiClientService.ReadAsync(c, null, Select + " where ($2::text is null or s.status = $2) order by s.created_at desc, s.id desc", ReadRow, cancellationToken, clock.UtcNow, status).ConfigureAwait(false);
        var covered = await CoveredAsync(rows.Select(r => r.View.CompanyId), cancellationToken).ConfigureAwait(false);
        return await WithNamesAsync(c, [.. await ReachedAsync(rows.Where(r => covered.Contains(r.View.CompanyId)), cancellationToken).ConfigureAwait(false)], clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReportScheduleView> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReportScheduleView> CreateAsync(ReportScheduleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanAsync(request, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into itg.report_schedules (id, company_id, name, source, format, definition, recipients, frequency, run_time, time_zone, weekday, month_day, next_run_at, status, consecutive_failures,
                                                  created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, 'active', 0, $14, $15, $14, $15, 1)
                """, cancellationToken, id, plan.Company, plan.Name, plan.Source, plan.Format, new JsonPayload(plan.Definition), plan.Recipients, plan.Frequency, plan.RunTime, plan.Zone, plan.Weekday, plan.MonthDay,
                plan.Next(now), now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ReportScheduleException(409, ReportScheduleException.NameTaken);
        }

        await LogAsync(c, tx, id, plan.Company, "create", [("name", null, plan.Name), ("source", null, plan.Source), ("frequency", null, plan.Frequency), ("recipients", null, string.Join(",", plan.Recipients))], now, cancellationToken).ConfigureAwait(false);
        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<ReportScheduleView> ChangeAsync(Guid id, ReportScheduleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanAsync(request, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var before = await LockAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        if (request.RowVersion is { } read && await IdentityDb.ScalarAsync<long>(c, tx, "select row_version from itg.report_schedules where id = $1", cancellationToken, id).ConfigureAwait(false) != read)
        {
            throw new ReportScheduleException(409, ReportScheduleException.Changed); // somebody else's change, or a run of the schedule, since the person read it (S1.99, R-3041)
        }

        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                update itg.report_schedules set company_id = $2, name = $3, source = $4, format = $5, definition = $6, recipients = $7, frequency = $8, run_time = $9, time_zone = $10, weekday = $11,
                       month_day = $12, next_run_at = $13, updated_at = $14, updated_by = $15, row_version = row_version + 1
                where id = $1
                """, cancellationToken, id, plan.Company, plan.Name, plan.Source, plan.Format, new JsonPayload(plan.Definition), plan.Recipients, plan.Frequency, plan.RunTime, plan.Zone, plan.Weekday, plan.MonthDay,
                plan.Next(now), now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ReportScheduleException(409, ReportScheduleException.NameTaken);
        }

        await LogAsync(c, tx, id, plan.Company, "update", [("name", before, plan.Name), ("recipients", null, string.Join(",", plan.Recipients)), ("frequency", null, plan.Frequency)], now, cancellationToken).ConfigureAwait(false);
        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public Task<ReportScheduleView> PauseAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, pause: true, cancellationToken);

    public Task<ReportScheduleView> ResumeAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, pause: false, cancellationToken);

    private async Task<ReportScheduleView> SwitchAsync(Guid id, bool pause, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        var current = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        if (!pause && current.Status != "paused")
        {
            throw new ReportScheduleException(400, ReportScheduleException.NotPaused);
        }

        if (pause != (current.Status == "paused"))
        {
            var next = ReportScheduleRules.NextRun(current.Frequency, current.RunTime, current.Weekday, current.MonthDay, TimeZoneInfo.FindSystemTimeZoneById(current.TimeZone), now);
            await IdentityDb.ExecuteAsync(c, tx, """
                update itg.report_schedules set status = $2, paused_reason = $3, consecutive_failures = case when $2 = 'active' then 0 else consecutive_failures end,
                       next_run_at = case when $2 = 'active' then $4 else next_run_at end, updated_at = $5, updated_by = $6, row_version = row_version + 1
                where id = $1
                """, cancellationToken, id, pause ? "paused" : "active", pause ? "errors.report_schedule.paused_by_person" : null, next, now, actor.UserId).ConfigureAwait(false);
            await LogAsync(c, tx, id, current.CompanyId, "update", [("status", current.Status, pause ? "paused" : "active")], now, cancellationToken).ConfigureAwait(false);
        }

        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task EndAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        var current = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "delete from itg.report_schedule_runs where schedule_id = $1", cancellationToken, id).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "delete from itg.report_schedules where id = $1", cancellationToken, id).ConfigureAwait(false);
        await LogAsync(c, tx, id, current.CompanyId, "delete", [("name", current.Name, null)], now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReportScheduleRunView>> RunsAsync(Guid id, int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
        return await ReadRunsAsync(c, "where r.schedule_id = $1", [id], limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReportScheduleRunView>> FailuresAsync(int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var companies = await Access.ApiClientService.ReadAsync(c, null, "select distinct company_id from itg.report_schedules", r => r.GetGuid(0), cancellationToken).ConfigureAwait(false);
        var covered = await CoveredAsync(companies, cancellationToken).ConfigureAwait(false);
        var all = await Access.ApiClientService.ReadAsync(c, null, Select + " where s.company_id = any($2)", ReadRow, cancellationToken, clock.UtcNow, covered.ToArray()).ConfigureAwait(false);
        var reached = (await ReachedAsync(all, cancellationToken).ConfigureAwait(false)).Select(r => r.View.Id).ToArray();
        return await ReadRunsAsync(c, "where r.status = 'failed' and r.due_at > $1 - interval '30 days' and r.schedule_id = any($2)", [clock.UtcNow, reached], limit, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReportScheduleRunView>> ReadRunsAsync(NpgsqlConnection c, string where, object[] args, int limit, CancellationToken ct) =>
        await Access.ApiClientService.ReadAsync(c, null, $"""
            select r.id, r.schedule_id, r.recipient_user_id, u.display_name, r.due_at, r.status, r.export_id, r.error_key, r.notified_at
            from itg.report_schedule_runs r left join iam.users u on u.id = r.recipient_user_id
            {where} order by r.due_at desc, r.id desc limit {Math.Clamp(limit <= 0 ? 50 : limit, 1, 200)}
            """, r => new ReportScheduleRunView(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetGuid(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8)), ct, args).ConfigureAwait(false);

    private sealed record Plan(Guid Company, string Name, string Source, string Format, string Definition, Guid[] Recipients, string Frequency, string RunTime, string Zone, int? Weekday, int? MonthDay)
    {
        public DateTimeOffset Next(DateTimeOffset after) => ReportScheduleRules.NextRun(Frequency, RunTime, Weekday, MonthDay, TimeZoneInfo.FindSystemTimeZoneById(Zone), after);
    }

    private async Task<Plan> PlanAsync(ReportScheduleRequest r, CancellationToken ct)
    {
        var name = (r.Name ?? string.Empty).Trim();
        var format = (r.Format ?? string.Empty).Trim().ToLowerInvariant();
        if (name.Length is < 1 or > 100 || string.IsNullOrWhiteSpace(r.Source) || format is not ("csv" or "xlsx") || r.CompanyId is not { } company || company == Guid.Empty)
        {
            throw new ReportScheduleException(400, ReportScheduleException.Invalid);
        }

        var frequency = (r.Frequency ?? string.Empty).Trim().ToLowerInvariant();
        if (ReportScheduleRules.TimingProblem(frequency, r.RunTime ?? string.Empty, r.Weekday, r.MonthDay) is not null)
        {
            throw new ReportScheduleException(400, ReportScheduleException.TimeInvalid);
        }

        if (!await caller.CoversCompanyAsync(ReportSchedulePermissions.Manage, company, ct).ConfigureAwait(false))
        {
            throw new ReportScheduleException(403, "errors.access.forbidden");
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        var zone = string.IsNullOrWhiteSpace(r.TimeZone)
            ? await IdentityDb.ScalarAsync<string>(c, null, "select time_zone from iam.users where id = $1", ct, actor.UserId).ConfigureAwait(false) ?? "UTC"
            : r.TimeZone.Trim();
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            throw new ReportScheduleException(400, ReportScheduleException.TimeInvalid);
        }

        var recipients = (r.Recipients ?? []).Where(x => x != Guid.Empty).Distinct().Order().ToArray();
        if (recipients.Length is < 1 or > ReportScheduleRules.MaxRecipients
            || await IdentityDb.ScalarAsync<long>(c, null, "select count(*) from iam.users u where id = any($1) and status = 'active' and not is_deleted and not is_system and " + AccountEnd.OpenSql("u", "$2"), ct, recipients, await AccountEnd.TodayAsync(c, null, clock.UtcNow, ct).ConfigureAwait(false)).ConfigureAwait(false) != recipients.Length)
        {
            throw new ReportScheduleException(400, ReportScheduleException.Recipients);
        }

        r = r with { Columns = UnattendedFiles.WithoutNames(readers, r.Source, r.Columns) }; // R-3902
        var request = new ExportRequest(r.Source, r.Query, r.Search, r.Sort, r.Columns?.Select(f => new ExportColumnRequest(f, null)).ToList(), format, null, company, r.Language);
        try
        {
            var check = await exports.CheckAsync(request, ct).ConfigureAwait(false);
            if (check.NeedsApproval)
            {
                throw new ReportScheduleException(400, ReportScheduleException.NeedsApproval);
            }

            if (check.ReasonRequired)
            {
                throw new ReportScheduleException(400, ReportScheduleException.NeedsReason);
            }
        }
        catch (ExportException e)
        {
            throw new ReportScheduleException(e.Status is >= 400 and < 500 ? e.Status : 400, e.ErrorKey);
        }

        var definition = new JsonObject
        {
            ["query"] = r.Query is { ValueKind: JsonValueKind.Object } q ? JsonNode.Parse(q.GetRawText()) : new JsonObject(),
            ["search"] = string.IsNullOrWhiteSpace(r.Search) ? null : r.Search.Trim(),
            ["sort"] = string.IsNullOrWhiteSpace(r.Sort) ? null : r.Sort.Trim(),
            ["language"] = string.IsNullOrWhiteSpace(r.Language) ? "en" : r.Language.Trim(),
            ["columns"] = new JsonArray([.. (r.Columns ?? []).Select(f => (JsonNode?)JsonValue.Create(f))]),
        };
        var labels = new JsonObject();
        foreach (var column in (r.Columns ?? []).Distinct(StringComparer.Ordinal))
        {
            if (r.Labels?.GetValueOrDefault(column)?.Trim() is { Length: > 0 } heading)
            {
                labels[column] = heading.Length > 200 ? heading[..200] : heading;
            }
        }

        if (labels.Count > 0)
        {
            definition["labels"] = labels;
        }

        return new Plan(company, name, r.Source.Trim(), format, definition.ToJsonString(), recipients, frequency, r.RunTime!, zone, frequency == "weekly" ? r.Weekday : null, frequency == "monthly" ? r.MonthDay : null);
    }

    private async Task RequireAsync(CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(ReportSchedulePermissions.Manage, ct).ConfigureAwait(false))
        {
            throw new ReportScheduleException(403, "errors.access.forbidden");
        }
    }

    /// <summary>The companies among these whose schedules the caller manages (R-2671): the schedules of another company are not found.</summary>
    private async Task<HashSet<Guid>> CoveredAsync(IEnumerable<Guid> companies, CancellationToken ct)
    {
        var covered = new HashSet<Guid>();
        foreach (var company in companies.Distinct())
        {
            if (await caller.CoversCompanyAsync(ReportSchedulePermissions.Manage, company, ct).ConfigureAwait(false))
            {
                covered.Add(company);
            }
        }

        return covered;
    }

    /// <summary>
    /// The schedules the caller reaches among these of companies they manage (G35, R-3947): all of them with the right to read every schedule; else those whose report the caller may read for that company, and
    /// the ones they made. A schedule names its report, its filter and who receives it.
    /// </summary>
    private async Task<List<Row>> ReachedAsync(IEnumerable<Row> rows, CancellationToken ct)
    {
        var known = new Dictionary<(string Permission, Guid Company), bool>();
        async Task<bool> HoldsAsync(string permission, Guid company)
        {
            if (!known.TryGetValue((permission, company), out var yes))
            {
                known[(permission, company)] = yes = await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false);
            }

            return yes;
        }

        var reached = new List<Row>();
        foreach (var row in rows)
        {
            var report = readers.FirstOrDefault(r => string.Equals(r.Code, row.View.Source, StringComparison.Ordinal))?.ReadPermission;
            if (row.View.OwnerId == actor.UserId || await HoldsAsync(ReadAll, row.View.CompanyId).ConfigureAwait(false) || (report is not null && await HoldsAsync(report, row.View.CompanyId).ConfigureAwait(false)))
            {
                reached.Add(row);
            }
        }

        return reached;
    }

    private async Task<string> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        var name = await IdentityDb.ScalarAsync<string>(c, tx, "select name from itg.report_schedules where id = $1 for update", ct, id).ConfigureAwait(false) ?? throw new ReportScheduleException(404, ReportScheduleException.NotFound);
        await FindAsync(c, tx, id, ct).ConfigureAwait(false); // not found when it belongs to a company the caller does not manage schedules of
        return name;
    }

    private async Task<ReportScheduleView> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        var rows = await Access.ApiClientService.ReadAsync(c, tx, Select + " where s.id = $2", ReadRow, ct, clock.UtcNow, id).ConfigureAwait(false);
        var view = (await WithNamesAsync(c, await ReachedAsync(rows, ct).ConfigureAwait(false), clock.UtcNow, ct, tx).ConfigureAwait(false)).SingleOrDefault();
        return view is not null && await caller.CoversCompanyAsync(ReportSchedulePermissions.Manage, view.CompanyId, ct).ConfigureAwait(false) ? view : throw new ReportScheduleException(404, ReportScheduleException.NotFound);
    }

    private sealed record Row(ReportScheduleView View, Guid[] Recipients);

    private static Row ReadRow(NpgsqlDataReader r) => new(new ReportScheduleView(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetGuid(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetGuid(7), [],
        r.GetString(9), r.GetString(10), r.GetString(11), r.IsDBNull(12) ? null : r.GetInt32(12), r.IsDBNull(13) ? null : r.GetInt32(13), r.GetFieldValue<DateTimeOffset>(14), r.IsDBNull(15) ? null : r.GetFieldValue<DateTimeOffset>(15),
        r.GetInt32(16), r.IsDBNull(17) ? null : r.GetString(17), (int)r.GetInt64(19), r.GetFieldValue<DateTimeOffset>(18), JsonSerializer.Deserialize<JsonElement>(r.GetString(20)), r.GetInt64(21)), r.GetFieldValue<Guid[]>(8));

    private static async Task<List<ReportScheduleView>> WithNamesAsync(NpgsqlConnection c, List<Row> rows, DateTimeOffset now, CancellationToken ct, NpgsqlTransaction? tx = null)
    {
        var ids = rows.SelectMany(r => r.Recipients).Distinct().ToArray();
        var people = (await Access.ApiClientService.ReadAsync(c, tx, "select id, display_name, status = 'active' and not is_deleted and not is_system and " + AccountEnd.OpenSql("u", "$2") + " from iam.users u where id = any($1)",
                r => new ReportRecipientView(r.GetGuid(0), r.GetString(1), r.GetBoolean(2)), ct, ids, await AccountEnd.TodayAsync(c, tx, now, ct).ConfigureAwait(false)).ConfigureAwait(false))
            .ToDictionary(x => x.UserId);
        return [.. rows.Select(r => r.View with { Recipients = [.. r.Recipients.Select(u => people.GetValueOrDefault(u) ?? new ReportRecipientView(u, null, false))] })];
    }

    private Task<int> LogAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, Guid company, string action, IReadOnlyList<(string Field, object? Before, object? After)> changes, DateTimeOffset now, CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var (field, before, after) in changes)
        {
            var node = new JsonObject { ["field"] = field };
            if (before is not null)
            {
                node["before"] = JsonSerializer.SerializeToNode(before);
            }

            node["after"] = after is null ? null : JsonSerializer.SerializeToNode(after);
            array.Add(node);
        }

        return AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, actor.UserId, audit.ActorKind, ReportScheduleCodes.Table, id, company, action, array, null, audit.CorrelationId, audit.IpAddress, audit.Source, actor.UserId)], ct);
    }
}
