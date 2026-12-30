using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>
/// File exchange administration (slice S1.74d, FR-KRN-INT-06, R-1520, R-2070 to R-2076). The person who saves an exchange becomes its owner, the person every run acts as, so an exchange can never do more
/// than somebody who set it up could do by hand. What it imports or exports is checked with that person's rights when it is saved and again at every run. A shared folder and an SFTP server belong to no company,
/// so the right is asked for all companies (R-2087): one company's administrator would otherwise read another company's files.
/// </summary>
public sealed class FileExchangeService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, IAuditContext audit, IPermissionChecker permissions, ICallerAccess caller,
    OutgoingLists lists, ImportCatalog imports, ExportFiles files, ISensitiveAccessLog accessLog,
    Contracts.Identity.IDeviceSessionGate? deviceGate = null) : IFileExchangeService
{
    private const string Select = """
        select e.id, e.name, e.company_id, e.direction, e.transport, e.connector_id, e.folder, e.owner_user_id, u.display_name, e.file_pattern, e.template_id, e.auto_commit, e.file_name, e.source, e.format,
               e.definition::text, e.frequency, e.run_time, e.time_zone, e.weekday, e.month_day, e.status, e.paused_reason, e.consecutive_failures, e.next_run_at, e.last_run_at, e.row_version, e.content, t.name_i18n::text,
               case when e.consecutive_failures > 0 then (select r.error_key from itg.file_exchange_runs r where r.exchange_id = e.id and r.status = 'failed' order by r.created_at desc, r.id desc limit 1) end
        from itg.file_exchanges e left join iam.users u on u.id = e.owner_user_id left join itg.import_templates t on t.id = e.template_id
        """;

    public async Task<IReadOnlyList<FileExchangeView>> ListAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, Select + " order by lower(e.name), e.id", ReadRow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileExchangeView> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileExchangeView> CreateAsync(FileExchangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanAsync(c, request, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SaveAsync(() => IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.file_exchanges (id, company_id, name, direction, transport, connector_id, folder, owner_user_id, file_pattern, template_id, auto_commit, file_name, source, format, definition,
                frequency, run_time, time_zone, weekday, month_day, next_run_at, content, consecutive_failures, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, 0, 'active', $23, $8, $23, $8, 1)
            """, cancellationToken, [id, .. plan.Values(actor.UserId), plan.Next(now), plan.Content, now])).ConfigureAwait(false);
        await LogAsync(c, tx, id, plan.Company, "create", [.. plan.Fields().Select(f => (f.Name, (object?)null, f.Value))], now, cancellationToken).ConfigureAwait(false);
        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<FileExchangeView> ChangeAsync(Guid id, FileExchangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
        var plan = await PlanAsync(c, request, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var before = await LockAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        if (request.RowVersion != before.RowVersion)
        {
            throw new FileExchangeException(409, "errors.data.conflict");
        }

        await SaveAsync(() => IdentityDb.ExecuteAsync(c, tx, """
            update itg.file_exchanges set company_id = $2, name = $3, direction = $4, transport = $5, connector_id = $6, folder = $7, owner_user_id = $8, file_pattern = $9, template_id = $10, auto_commit = $11,
                file_name = $12, source = $13, format = $14, definition = $15, frequency = $16, run_time = $17, time_zone = $18, weekday = $19, month_day = $20, next_run_at = $21, content = $22,
                updated_at = $23, updated_by = $8, row_version = row_version + 1
            where id = $1
            """, cancellationToken, [id, .. plan.Values(actor.UserId), plan.Next(now), plan.Content, now])).ConfigureAwait(false);
        var old = Plan.Of(before).ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal);
        var changes = plan.Fields().Where(f => !Plan.Same(old.GetValueOrDefault(f.Name), f.Value)).Select(f => (f.Name, old.GetValueOrDefault(f.Name), f.Value)).ToList();
        changes.Add(("owner_user_id", before.OwnerId, actor.UserId));
        await LogAsync(c, tx, id, plan.Company, "update", changes, now, cancellationToken).ConfigureAwait(false);
        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public Task<FileExchangeView> PauseAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, "pause", cancellationToken);

    public Task<FileExchangeView> ResumeAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, "resume", cancellationToken);

    public Task<FileExchangeView> RunNowAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, "run", cancellationToken);

    private async Task<FileExchangeView> SwitchAsync(Guid id, string action, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = await LockAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        if (action == "resume" && current.Status != "paused")
        {
            throw new FileExchangeException(409, FileExchangeException.NotPaused);
        }

        // An exchange that paused itself after three failures lets the files under way finish; a person may still say stop (re-check of S1.74d, N1).
        var pausedItself = current is { Status: "paused", PausedReason: FileExchangeException.TooManyFailures };
        if (action != "resume" && current.Status != "active" && !(action == "pause" && pausedItself))
        {
            throw new FileExchangeException(409, FileExchangeException.NotActive);
        }

        var next = action == "run" ? now : FileExchangeRules.NextRun(current.Frequency, current.RunTime, current.Weekday, current.MonthDay, TimeZoneInfo.FindSystemTimeZoneById(current.TimeZone), now);
        var status = action == "pause" ? "paused" : "active";
        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.file_exchanges set status = $2, paused_reason = $3, consecutive_failures = case when $4 then 0 else consecutive_failures end, next_run_at = $5, updated_at = $6, updated_by = $7, row_version = row_version + 1
            where id = $1
            """, cancellationToken, id, status, action == "pause" ? FileExchangeException.PausedByPerson : null, action == "resume", next, now, actor.UserId).ConfigureAwait(false);
        await LogAsync(c, tx, id, current.CompanyId, action == "run" ? "update" : "status", [action == "run" ? ("next_run_at", current.NextRunAt, next) : action == "pause" && pausedItself ? ("paused_reason", current.PausedReason, FileExchangeException.PausedByPerson) : ("status", current.Status, status)], now, cancellationToken).ConfigureAwait(false);
        var view = await FindAsync(c, tx, id, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<IReadOnlyList<FileExchangeRunView>> RunsAsync(Guid id, int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, """
            select r.id, r.exchange_id, r.due_at, r.status, r.file_name, r.size_bytes, r.sha256, coalesce(f.storage_key <> $3, false), r.import_batch_id, r.export_id, r.attempts, r.error_key, r.created_at, r.finished_at, case when f.storage_key <> $3 then f.id end
            from itg.file_exchange_runs r left join doc.files f on f.id = r.archive_file_id where r.exchange_id = $1 order by r.created_at desc, r.id desc limit $2
            """, r => new FileExchangeRunView(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3), Text(r, 4), r.IsDBNull(5) ? null : r.GetInt64(5), Text(r, 6), r.GetBoolean(7), Id(r, 8), Id(r, 9),
                r.GetInt32(10), Text(r, 11), r.GetFieldValue<DateTimeOffset>(12), Time(r, 13), Id(r, 14)), cancellationToken, id, Math.Clamp(limit <= 0 ? 50 : limit, 1, 200), Erp.Kernel.Contracts.Documents.FileStatuses.PurgedKey).ConfigureAwait(false);
    }

    public async Task<FileExchangeFile> ArchivedFileAsync(Guid id, Guid runId, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
        var run = (await ApiClientService.ReadAsync(c, null, """
            select r.owner_user_id, r.archive_file_id, coalesce(r.file_name, ''), b.template_id, x.entity_type, x.filter::text, x.format, x.company_id
            from itg.file_exchange_runs r left join itg.import_batches b on b.id = r.import_batch_id left join itg.export_jobs x on x.id = r.export_id where r.id = $1 and r.exchange_id = $2
            """, r => (Owner: r.GetGuid(0), File: Id(r, 1), Name: r.GetString(2), Template: Id(r, 3), Source: Text(r, 4), Filter: Text(r, 5), Format: Text(r, 6), Company: Id(r, 7)), cancellationToken, runId, id).ConfigureAwait(false)).SingleOrDefault();
        if (run.Owner == Guid.Empty)
        {
            throw new FileExchangeException(404, FileExchangeException.NotFound);
        }

        if (run.Owner != actor.UserId)
        {
            throw new FileExchangeException(403, FileExchangeException.NotYours); // the export centre's rule: a log is visible to its administrators, the files are their maker's
        }

        if (run.File is not { } file)
        {
            throw new FileExchangeException(404, FileExchangeException.NoArchive);
        }

        // The right to what this file holds is asked again, from the import or export it became: a person who lost it no longer reads an old copy, whatever the exchange was changed to since. A copy that became
        // neither is a rates file, the only kind that is kept without one.
        (int Status, string Key)? problem = null;
        var may = run switch
        {
            { Template: { } template } => await ImportRightAsync(c, template, cancellationToken).ConfigureAwait(false) is not null,
            { Source: { } source, Filter: { } filter, Company: { } company } => (problem = await lists.ProblemAsync(ExportOf(filter, source, run.Format ?? "csv", company), cancellationToken).ConfigureAwait(false)) is null,
            _ => await MayWriteRatesAsync(caller, cancellationToken).ConfigureAwait(false),
        };
        if (!may)
        {
            throw new FileExchangeException(403, problem is { } p && PhoneGate.IsRefusal(p.Key) ? p.Key : "errors.access.forbidden"); // a phone is told to pass the check (R-3196)
        }

        // A phone is asked as for the export or the problem file with the same rows (R-2626).
        var function = run.Source is { } list ? await lists.HoldsPayAsync(list, run.Company, cancellationToken).ConfigureAwait(false) ? Contracts.Identity.MobileCodes.PayFunction : null
            : run.Template is { } used && await ImportRightAsync(c, used, cancellationToken).ConfigureAwait(false) is { } entity ? imports.Find(entity)?.PhoneGate : null;
        if (await PhoneGate.RefusalAsync(deviceGate, function, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            throw new FileExchangeException(403, refused);
        }

        try
        {
            var content = await files.ReadAsync(file, runId, cancellationToken, FileExchangeCodes.RunsTable).ConfigureAwait(false);
            await accessLog.RecordAsync(FileExchangeCodes.RunsTable, runId, ["content"], "view", 1, cancellationToken).ConfigureAwait(false);
            return new FileExchangeFile(content, run.Name);
        }
        catch (ExportException e)
        {
            throw new FileExchangeException(e.Status, FileExchangeException.NoArchive);
        }
    }

    // ------------------------------------------------------------------ planning

    private sealed record Plan(Guid Company, string Name, string Direction, string Transport, Guid? Connector, string Folder, string? Pattern, Guid? Template, bool AutoCommit, string? FileName, string? Source, string? Format,
        string? Definition, string Frequency, string RunTime, string Zone, int? Weekday, int? MonthDay, string Content)
    {
        public DateTimeOffset Next(DateTimeOffset after) => FileExchangeRules.NextRun(Frequency, RunTime, Weekday, MonthDay, TimeZoneInfo.FindSystemTimeZoneById(Zone), after);

        public object?[] Values(Guid owner) => [Company, Name, Direction, Transport, Connector, Folder, owner, Pattern, Template, AutoCommit, FileName, Source, Format, Definition is null ? null : new JsonPayload(Definition),
            Frequency, RunTime, Zone, Weekday, MonthDay];

        public IReadOnlyList<(string Name, object? Value)> Fields() => List(Company, Name, Direction, Transport, Connector, Folder, Pattern, Template, AutoCommit, FileName, Source, Format, Frequency, RunTime, Zone, Weekday, MonthDay, Content, Definition is null ? null : JsonNode.Parse(Definition));

        public static IReadOnlyList<(string Name, object? Value)> Of(FileExchangeView v) => List(v.CompanyId, v.Name, v.Direction, v.Transport, v.ConnectorId, v.Folder, v.FilePattern, v.TemplateId, v.AutoCommit, v.FileName, v.Source, v.Format,
            v.Frequency, v.RunTime, v.TimeZone, v.Weekday, v.MonthDay, v.Content, v.Definition is { } d ? JsonNode.Parse(d.GetRawText()) : null);

        public static bool Same(object? a, object? b) => a is JsonNode x && b is JsonNode y ? JsonNode.DeepEquals(x, y) : Equals(a, b);

        private static IReadOnlyList<(string Name, object? Value)> List(params object?[] v) =>
        [
            ("company_id", v[0]), ("name", v[1]), ("direction", v[2]), ("transport", v[3]), ("connector_id", v[4]), ("folder", v[5]), ("file_pattern", v[6]), ("template_id", v[7]), ("auto_commit", v[8]), ("file_name", v[9]),
            ("source", v[10]), ("format", v[11]), ("frequency", v[12]), ("run_time", v[13]), ("time_zone", v[14]), ("weekday", v[15]), ("month_day", v[16]), ("content", v[17]),
            ("definition", v[18]), // the columns, the filter and the order of what leaves the company
        ];
    }

    private async Task<Plan> PlanAsync(NpgsqlConnection c, FileExchangeRequest r, CancellationToken ct)
    {
        static FileExchangeException Bad(string key) => new(400, key);
        var name = (r.Name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl) || r.Direction is not ("inbound" or "outbound") || r.Transport is not ("folder" or "sftp") || r.CompanyId is not { } company || company == Guid.Empty)
        {
            throw Bad(FileExchangeException.Invalid);
        }

        if (!await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from org.companies where id = $1 and not is_deleted)", ct, company).ConfigureAwait(false))
        {
            throw Bad(FileExchangeException.Invalid);
        }

        var folder = FileExchangeRules.Folder(r.Folder) ?? throw Bad(FileExchangeException.FolderInvalid);
        Guid? connector = null;
        if (r.Transport == "sftp")
        {
            connector = (await SftpServers.ListAsync(c, null, ct).ConfigureAwait(false)).SingleOrDefault(s => s.Id == r.ConnectorId && s is { Status: "active", SetByOperator: true, HasCredential: true })?.Id
                ?? throw Bad(FileExchangeException.ConnectorInvalid);
        }

        var frequency = (r.Frequency ?? string.Empty).Trim().ToLowerInvariant();
        if (FileExchangeRules.TimingProblem(frequency, r.RunTime ?? string.Empty, r.Weekday, r.MonthDay) is not null)
        {
            throw Bad(FileExchangeException.TimeInvalid);
        }

        var zone = string.IsNullOrWhiteSpace(r.TimeZone) ? await IdentityDb.ScalarAsync<string>(c, null, "select time_zone from iam.users where id = $1", ct, actor.UserId).ConfigureAwait(false) ?? "UTC" : r.TimeZone.Trim();
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            throw Bad(FileExchangeException.TimeInvalid);
        }

        int? weekday = frequency == "weekly" ? r.Weekday : null, monthDay = frequency == "monthly" ? r.MonthDay : null;
        if (r.Direction == "inbound")
        {
            var pattern = (r.FilePattern ?? string.Empty).Trim();
            if (!FileExchangeRules.IsPattern(pattern))
            {
                throw Bad(FileExchangeException.PatternInvalid);
            }

            var content = string.IsNullOrWhiteSpace(r.Content) ? FileExchangeCodes.Import : r.Content.Trim();
            if (content == FileExchangeCodes.Rates)
            {
                if (r.TemplateId is not null)
                {
                    throw Bad(FileExchangeException.TemplateInvalid);
                }

                if (!await MayWriteRatesAsync(caller, ct).ConfigureAwait(false))
                {
                    throw new FileExchangeException(403, FileExchangeException.RatesForbidden);
                }

                return r.AutoCommit is not true ? throw Bad(FileExchangeException.RatesNeedCommit)
                    : new Plan(company, name, "inbound", r.Transport, connector, folder, pattern, null, true, null, null, null, null, frequency, r.RunTime!, zone, weekday, monthDay, FileExchangeCodes.Rates);
            }

            if (content != FileExchangeCodes.Import)
            {
                throw Bad(FileExchangeException.Invalid);
            }

            if (r.TemplateId is not { } template || await ImportRightAsync(c, template, ct).ConfigureAwait(false) is null)
            {
                throw Bad(FileExchangeException.TemplateInvalid);
            }

            return new Plan(company, name, "inbound", r.Transport, connector, folder, pattern, template, r.AutoCommit ?? false, null, null, null, null, frequency, r.RunTime!, zone, weekday, monthDay, FileExchangeCodes.Import);
        }

        var fileName = (r.FileName ?? string.Empty).Trim();
        var format = (r.Format ?? string.Empty).Trim().ToLowerInvariant();
        if (r.Content is not (null or "" or FileExchangeCodes.Export) || !FileExchangeRules.IsBaseName(fileName) || string.IsNullOrWhiteSpace(r.Source) || format is not ("csv" or "xlsx"))
        {
            throw Bad(FileExchangeException.Invalid);
        }

        var definition = new JsonObject
        {
            ["query"] = r.Query is { ValueKind: JsonValueKind.Object } q ? JsonNode.Parse(q.GetRawText()) : new JsonObject(),
            ["search"] = string.IsNullOrWhiteSpace(r.Search) ? null : r.Search.Trim(),
            ["sort"] = string.IsNullOrWhiteSpace(r.Sort) ? null : r.Sort.Trim(),
            ["language"] = string.IsNullOrWhiteSpace(r.Language) ? "en" : r.Language.Trim(),
            ["columns"] = new JsonArray([.. (lists.Sent(r.Source, r.Columns) ?? []).Select(f => (JsonNode?)JsonValue.Create(f))]),
        }.ToJsonString();
        if (await lists.ProblemAsync(ExportOf(definition, r.Source.Trim(), format, company), ct).ConfigureAwait(false) is { } problem)
        {
            throw new FileExchangeException(problem.Status, problem.Key);
        }

        return new Plan(company, name, "outbound", r.Transport, connector, folder, null, null, false, fileName, r.Source.Trim(), format, definition, frequency, r.RunTime!, zone, weekday, monthDay, FileExchangeCodes.Export);
    }

    /// <summary>The import type a template writes, when the caller may import it; null when the template is unknown or switched off, or the caller may not.</summary>
    private async Task<string?> ImportRightAsync(NpgsqlConnection c, Guid template, CancellationToken ct)
    {
        var entity = await IdentityDb.ScalarAsync<string?>(c, null, "select entity_type from itg.import_templates where id = $1 and is_active", ct, template).ConfigureAwait(false);
        return entity is not null && imports.Find(entity) is { } type && await permissions.HasPermissionAsync(ImportPermissions.Manage, ct).ConfigureAwait(false)
            && await permissions.HasPermissionAsync(type.Permission, ct).ConfigureAwait(false) ? entity : null;
    }

    /// <summary>Rates apply to every company, so a rate source needs the right for all of them, as typing a rate does.</summary>
    private static ValueTask<bool> MayWriteRatesAsync(ICallerAccess caller, CancellationToken ct) => caller.CoversCompanyAsync(Contracts.Org.CurrencyPermissions.RatesManage, null, ct);

    /// <summary>The request of a stored definition, the exchange's own (columns by name) or an export's (columns with their labels).</summary>
    internal static ExportRequest ExportOf(string definition, string source, string format, Guid company)
    {
        using var doc = JsonDocument.Parse(definition);
        var d = doc.RootElement;
        string? Value(string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var columns = d.TryGetProperty("columns", out var cols) && cols.ValueKind == JsonValueKind.Array && cols.GetArrayLength() > 0 ? cols.EnumerateArray().Select(x => new ExportColumnRequest(x.ValueKind == JsonValueKind.Object ? x.GetProperty("field").GetString() : x.GetString(), null)).ToList() : null;
        return new ExportRequest(source, d.TryGetProperty("query", out var q) ? q.Clone() : null, Value("search"), Value("sort"), columns, format, null, company, Value("language") ?? "en");
    }

    // ------------------------------------------------------------------ helpers

    private Task<NpgsqlConnection> OpenAsync(CancellationToken ct) => IdentityDb.OpenAsync(tenant.DataSource, ct);

    private async Task RequireAsync(CancellationToken ct)
    {
        if (!await caller.CoversCompanyAsync(FileExchangePermissions.Manage, null, ct).ConfigureAwait(false))
        {
            throw new FileExchangeException(403, "errors.access.forbidden");
        }
    }

    private static async Task SaveAsync(Func<Task<int>> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new FileExchangeException(409, FileExchangeException.NameTaken);
        }
    }

    private static async Task<FileExchangeView> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from itg.file_exchanges where id = $1 for update", ct, id).ConfigureAwait(false);
        return await FindAsync(c, tx, id, ct).ConfigureAwait(false);
    }

    /// <summary>One exchange, or 404 when there is none.</summary>
    private static async Task<FileExchangeView> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        var view = (await ApiClientService.ReadAsync(c, tx, Select + " where e.id = $1", ReadRow, ct, id).ConfigureAwait(false)).SingleOrDefault();
        return view ?? throw new FileExchangeException(404, FileExchangeException.NotFound);
    }

    private static FileExchangeView ReadRow(NpgsqlDataReader r)
    {
        JsonElement? definition = null;
        if (!r.IsDBNull(15))
        {
            using var doc = JsonDocument.Parse(r.GetString(15));
            definition = doc.RootElement.Clone();
        }

        return new FileExchangeView(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetString(4), Id(r, 5), r.GetString(6), r.GetGuid(7), Text(r, 8), Text(r, 9), Id(r, 10), r.GetBoolean(11), Text(r, 12), Text(r, 13), Text(r, 14),
            definition, r.GetString(16), r.GetString(17), r.GetString(18), Int(r, 19), Int(r, 20), r.GetString(21), Text(r, 22), r.GetInt32(23), r.GetFieldValue<DateTimeOffset>(24), Time(r, 25), r.GetInt64(26), r.GetString(27))
        {
            AllCompanies = r.GetString(3) == "outbound" && definition is { } d && OutgoingLists.CompanyFilters(d.TryGetProperty("query", out var q) ? q : default).Count == 0,
            LastErrorKey = Text(r, 29),
            TemplateName = r.IsDBNull(28) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(28)),
        };
    }

    private static string? Text(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static Guid? Id(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);

    private static int? Int(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    private static DateTimeOffset? Time(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);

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

        return AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, actor.UserId, audit.ActorKind, FileExchangeCodes.Table, id, company, action, array, null, audit.CorrelationId, audit.IpAddress, audit.Source, actor.UserId)], ct);
    }
}
