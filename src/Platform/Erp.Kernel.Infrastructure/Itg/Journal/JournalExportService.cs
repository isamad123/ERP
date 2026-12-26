using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Journal;

/// <summary>
/// Journals and their export files (slice S1.45, FR-HRM-PAY-30, FR-XM-27): builds a journal from accounting events and the customer's account mappings, refuses one
/// that is incomplete (a fact without a mapping) or unbalanced, writes the file in a layout the customer defined (option list <c>itg.journal_formats</c>) into the file
/// store with its checksum, and records which events went into it. The same events in the same format find their file again, byte for byte. Nothing is posted and no
/// ledger exists (D-43): the file is the hand-over. Callers check their permission; this service never reads an employee.
/// </summary>
public sealed class JournalExportService(
    ITenantConnectionProvider tenant,
    IClock clock,
    IAuditContext audit,
    IOptionListReader options,
    ExportFiles files,
    AccountingEventStore events) : IJournalExports
{
    private sealed record EventRow(Guid Id, Guid CompanyId, string SourceModule, string SourceType, Guid SourceId, int Version, DateOnly Date, string Currency, decimal Debit, decimal Credit, string Lines,
        Guid? SupersedesId, bool Superseded, Guid? ExportId, DateTimeOffset CreatedAt);

    private const string EventColumns = """
        e.id, e.company_id, e.source_module, e.source_type, e.source_id, e.posting_version, e.event_date, e.currency_code, e.total_debit, e.total_credit, e.lines::text, e.supersedes_event_id,
        exists (select 1 from itg.accounting_events s where s.company_id = e.company_id and s.supersedes_event_id = e.id),
        (select x.export_id from itg.accounting_event_exports x where x.event_id = e.id limit 1), e.created_at
        """;

    public async Task<IReadOnlyList<AccountingEventView>> WaitingAsync(Guid companyId, string? sourceType, Guid? sourceId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await ReadAsync(c, null, $"""
            select {EventColumns} from itg.accounting_events e
            where e.company_id = $1 and ($2::text is null or e.source_type = $2) and ($3::uuid is null or e.source_id = $3)
              and jsonb_array_length(e.lines -> 'facts') > 0
              and not exists (select 1 from itg.accounting_events s where s.company_id = e.company_id and s.supersedes_event_id = e.id)
              and not exists (select 1 from itg.accounting_event_exports x where x.event_id = e.id)
            order by e.event_date, e.created_at, e.id
            """, cancellationToken, companyId, sourceType, sourceId).ConfigureAwait(false);
        return [.. rows.Select(View)];
    }

    public async Task<IReadOnlyList<AccountingEventView>> EventsOfAsync(Guid companyId, string sourceModule, Guid sourceId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await ReadAsync(c, null, $"select {EventColumns} from itg.accounting_events e where e.company_id = $1 and e.source_module = $2 and e.source_id = $3 order by e.posting_version desc",
            cancellationToken, companyId, sourceModule, sourceId).ConfigureAwait(false);
        return [.. rows.Select(View)];
    }

    public async Task<IReadOnlyList<JournalSourceState>> StatesAsync(IReadOnlyCollection<Guid> companyIds, string sourceModule, IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(companyIds);
        ArgumentNullException.ThrowIfNull(sourceIds);
        if (companyIds.Count == 0 || sourceIds.Count == 0)
        {
            return [];
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = c.CreateCommand();
        command.CommandText = """
            select e.company_id, e.source_id, count(*) filter (where x.found is null)::int, count(*) filter (where x.found)::int
              from itg.accounting_events e
              left join lateral (select true as found from itg.accounting_event_exports x where x.event_id = e.id limit 1) x on true
             where e.company_id = any($1) and e.source_module = $2 and e.source_id = any($3) and jsonb_array_length(e.lines -> 'facts') > 0
               and not exists (select 1 from itg.accounting_events s where s.company_id = e.company_id and s.supersedes_event_id = e.id)
             group by e.company_id, e.source_id
            """;
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = companyIds.ToArray() });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = sourceModule });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = sourceIds.ToArray() });
        var states = new List<JournalSourceState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            states.Add(new JournalSourceState(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        return states;
    }

    public async Task<IReadOnlyList<JournalFactSum>> FactSumsAsync(Guid companyId, string sourceModule, IReadOnlyCollection<Guid> sourceIds, IReadOnlyCollection<string> sourceTypes, DateOnly firstDay, DateOnly lastDay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(sourceTypes);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = c.CreateCommand();
        command.CommandText = """
            select e.source_type, e.source_id, e.lines ->> 'reference', trim(e.currency_code), f ->> 'kind', f ->> 'key', sum((f ->> 'amount')::numeric)
              from itg.accounting_events e, jsonb_array_elements(e.lines -> 'facts') f
             where e.company_id = $1 and e.source_module = $2 and (e.source_id = any($3) or (e.source_type = any($4) and e.event_date between $5 and $6))
               and not exists (select 1 from itg.accounting_events s where s.company_id = e.company_id and s.supersedes_event_id = e.id)
             group by e.source_type, e.source_id, e.lines ->> 'reference', e.currency_code, f ->> 'kind', f ->> 'key'
             order by e.source_type, e.lines ->> 'reference', e.source_id, f ->> 'kind', f ->> 'key'
            """;
        foreach (var value in new object[] { companyId, sourceModule, sourceIds.ToArray(), sourceTypes.ToArray(), firstDay, lastDay })
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = value });
        }

        var sums = new List<JournalFactSum>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sums.Add(new JournalFactSum(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetDecimal(6)));
        }

        return sums;
    }

    public async Task<JournalPreview> PreviewAsync(Guid companyId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await LoadAsync(c, null, companyId, eventIds, requireOpen: false, cancellationToken).ConfigureAwait(false);
        var build = await BuildAsync(c, null, companyId, rows, cancellationToken).ConfigureAwait(false);
        return Preview(build);
    }

    public async Task<JournalExportView> ExportAsync(Guid companyId, IReadOnlyList<Guid> eventIds, string formatCode, Guid actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var ids = eventIds.Distinct().OrderBy(i => i).ToList();
        if (ids.Count == 0)
        {
            throw new JournalException("errors.journal.no_events");
        }

        var format = await FormatAsync(formatCode, cancellationToken).ConfigureAwait(false);
        var setKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(formatCode + "|" + string.Join(',', ids)))).ToLowerInvariant();
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var existing = await FindBySetAsync(c, companyId, setKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing with { Reused = true };
        }

        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtextextended($1, 0))", cancellationToken, $"journal:{companyId}").ConfigureAwait(false);
        existing = await FindBySetAsync(c, companyId, setKey, cancellationToken, tx).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing with { Reused = true };
        }

        var rows = await LoadAsync(c, tx, companyId, ids, requireOpen: true, cancellationToken).ConfigureAwait(false);
        var build = await BuildAsync(c, tx, companyId, rows, cancellationToken).ConfigureAwait(false);
        if (!build.Complete)
        {
            throw new JournalException("errors.journal.incomplete", 409, new { unmapped = build.Unmapped.Select(u => new { kind = u.Kind, key = u.Key, allocation = u.Allocation }) });
        }

        if (build.Lines.Count == 0)
        {
            throw new JournalException("errors.journal.no_lines");
        }

        if (!build.Balanced)
        {
            throw new JournalException("errors.journal.unbalanced", 409);
        }

        var currencies = rows.Select(r => r.Currency).Distinct(StringComparer.Ordinal).ToList();
        if (currencies.Count != 1)
        {
            throw new JournalException("errors.journal.mixed_currency", 409);
        }

        var now = clock.UtcNow;
        var exportId = Guid.CreateVersion7(now);
        var from = rows.Min(r => r.Date);
        var to = rows.Max(r => r.Date);
        var content = JournalFiles.Write(format, build.Lines);
        var name = JournalFiles.FileName(format, $"journal-{formatCode}-{from:yyyyMMdd}-{to:yyyyMMdd}-{exportId.ToString("N")[^8..]}");
        var fileId = await files.StoreAsync(content, name, JournalFiles.ContentType(format), companyId, exportId, null, cancellationToken, JournalCodes.OwnerType, "journal_export").ConfigureAwait(false);
        var checksum = FileValidation.Checksum(content);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.journal_exports (id, company_id, period_from, period_to, format, event_count, file_id, status, checksum, line_count, total_debit, currency_code, event_set_key,
                created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, 'generated', $8, $9, $10, $11, $12, $13, $14, $13, $14, 1)
            """, cancellationToken, exportId, companyId, from, to, formatCode, rows.Count, fileId, checksum, build.Lines.Count, build.TotalDebit, currencies[0], setKey, now, actorId).ConfigureAwait(false);
        foreach (var r in rows)
        {
            await IdentityDb.ExecuteAsync(c, tx, "insert into itg.accounting_event_exports (event_id, export_id, exported_at) values ($1, $2, $3)", cancellationToken, r.Id, exportId, now).ConfigureAwait(false);
        }

        await LogAsync(c, tx, exportId, companyId, "create", actorId, now, [("format", null, formatCode), ("events", null, rows.Count), ("lines", null, build.Lines.Count), ("checksum", null, checksum)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JournalExportView(exportId, companyId, formatCode, from, to, rows.Count, build.Lines.Count, build.TotalDebit, currencies[0], checksum, fileId, "generated", actorId, now, false);
    }

    public async Task<IReadOnlyList<JournalExportView>> HistoryAsync(Guid companyId, int limit, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ExportsAsync(c, null, "where company_id = $1 order by created_at desc, id desc limit $2", cancellationToken, companyId, Math.Clamp(limit, 1, 500)).ConfigureAwait(false);
    }

    public async Task<JournalExportView?> FindAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var list = await ExportsAsync(c, null, "where company_id = $1 and id = $2", cancellationToken, companyId, exportId).ConfigureAwait(false);
        return list.Count > 0 ? list[0] : null;
    }

    public async Task<JournalFileContent> ReadFileAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken)
    {
        var export = await FindAsync(companyId, exportId, cancellationToken).ConfigureAwait(false) ?? throw new JournalException("errors.journal.export_not_found", 404);
        var content = await files.ReadAsync(export.FileId, exportId, cancellationToken, JournalCodes.OwnerType).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var file = await FileRows.FindAsync(c, null, export.FileId, cancellationToken).ConfigureAwait(false) ?? throw new JournalException("errors.journal.export_not_found", 404);
        return new JournalFileContent(content, file.ContentType, file.FileName, file.Checksum);
    }

    public async Task<IReadOnlyList<string>> FormatsAsync(CancellationToken cancellationToken)
    {
        var items = await options.ItemsAsync(JournalCodes.FormatList, true, cancellationToken).ConfigureAwait(false);
        return [.. items.Where(i => JournalFiles.ParseFormat(i.Code, i.Attributes, out _) is not null).Select(i => i.Code).OrderBy(x => x, StringComparer.Ordinal)];
    }

    public async Task<AccountingEventResult> ReverseAsync(Guid companyId, Guid eventId, Guid actorId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var first = await ReadAsync(c, tx, $"select {EventColumns} from itg.accounting_events e where e.company_id = $1 and e.id = $2", cancellationToken, companyId, eventId).ConfigureAwait(false);
        if (first.Count == 0)
        {
            throw new JournalException("errors.journal.event_not_found", 404);
        }

        // The same lock the posting stub takes for the source, so two reversals of one event queue up and the second sees the first.
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtextextended($1, 0))", cancellationToken, $"acc:{companyId}:{first[0].SourceModule}:{first[0].SourceId}").ConfigureAwait(false);
        var found = await ReadAsync(c, tx, $"select {EventColumns} from itg.accounting_events e where e.company_id = $1 and e.id = $2", cancellationToken, companyId, eventId).ConfigureAwait(false);
        var row = found[0];
        if (row.ExportId is null)
        {
            throw new JournalException("errors.journal.not_exported", 409);
        }

        if (row.Superseded)
        {
            throw new JournalException("errors.journal.already_reversed", 409);
        }

        var (reference, _, facts) = AccountingEventStore.Read(row.Lines);
        if (facts.Count == 0)
        {
            throw new JournalException("errors.journal.nothing_to_reverse", 409);
        }

        var result = await events.RaiseAsync(new AccountingEventRequest(companyId, row.SourceModule, row.SourceType, row.SourceId, "REV-" + reference, row.Date, row.Currency, JournalRules.Negate(facts), actorId),
            reference, c, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<JournalFormat> FormatAsync(string code, CancellationToken ct)
    {
        var items = await options.ItemsAsync(JournalCodes.FormatList, true, ct).ConfigureAwait(false);
        var item = items.FirstOrDefault(i => string.Equals(i.Code, code, StringComparison.Ordinal)) ?? throw new JournalException("errors.journal.format_unknown", 400);
        return JournalFiles.ParseFormat(item.Code, item.Attributes, out var error) ?? throw new JournalException(error ?? "errors.journal.format_invalid", 409);
    }

    private static async Task<JournalBuild> BuildAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid companyId, IReadOnlyList<EventRow> rows, CancellationToken ct)
    {
        var mappings = new List<JournalMapping>();
        await using (var q = IdentityDb.Command(c, tx, "select source_kind, source_key, allocation_key, debit_account, credit_account from itg.account_mappings where company_id = $1 order by created_at, id", companyId))
        await using (var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                mappings.Add(new JournalMapping(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4)));
            }
        }

        var inputs = rows.Select(r =>
        {
            var (reference, reverses, facts) = AccountingEventStore.Read(r.Lines);
            return new JournalEventInput(r.Id, reference, r.Date, r.Currency, reverses, facts);
        }).ToList();
        return JournalRules.Build(inputs, mappings);
    }

    private static JournalPreview Preview(JournalBuild b) => new(
        [.. b.Lines.Select(l => new JournalLineView(l.LineNo, l.Reference, l.Date, l.Account, l.Debit, l.Credit, l.Currency, l.Allocation, l.Project, l.Memo, l.Reverses))],
        [.. b.Unmapped.Select(u => new JournalUnmappedView(u.Kind, u.Key, u.Allocation))], b.TotalDebit, b.TotalCredit, b.Balanced, b.Complete, b.Complete && b.Balanced && b.Lines.Count > 0);

    private static async Task<IReadOnlyList<EventRow>> LoadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid companyId, IReadOnlyList<Guid> ids, bool requireOpen, CancellationToken ct)
    {
        var rows = await ReadAsync(c, tx, $"select {EventColumns} from itg.accounting_events e where e.company_id = $1 and e.id = any($2) order by e.event_date, e.created_at, e.id", ct, companyId, ids.ToArray()).ConfigureAwait(false);
        if (rows.Count != ids.Distinct().Count())
        {
            throw new JournalException("errors.journal.event_not_found", 404);
        }

        if (requireOpen)
        {
            if (rows.Any(r => r.ExportId is not null))
            {
                throw new JournalException("errors.journal.already_exported", 409);
            }

            if (rows.Any(r => r.Superseded))
            {
                throw new JournalException("errors.journal.superseded", 409);
            }
        }

        return rows;
    }

    private static async Task<List<EventRow>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params object?[] values)
    {
        var list = new List<EventRow>();
        await using var q = IdentityDb.Command(c, tx, sql, values);
        await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new EventRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetGuid(4), r.GetInt32(5), DateOnly.FromDateTime(r.GetDateTime(6)), r.GetString(7).Trim(), r.GetDecimal(8), r.GetDecimal(9), r.GetString(10),
                r.IsDBNull(11) ? null : r.GetGuid(11), r.GetBoolean(12), r.IsDBNull(13) ? null : r.GetGuid(13), r.GetFieldValue<DateTimeOffset>(14)));
        }

        return list;
    }

    private static AccountingEventView View(EventRow r)
    {
        var (reference, _, facts) = AccountingEventStore.Read(r.Lines);
        return new AccountingEventView(r.Id, r.CompanyId, r.SourceModule, r.SourceType, r.SourceId, reference, r.Version, r.Date, r.Currency, r.Debit, r.Credit, facts.Count, r.SupersedesId, r.Superseded, r.ExportId, r.CreatedAt);
    }

    private static async Task<JournalExportView?> FindBySetAsync(NpgsqlConnection c, Guid companyId, string setKey, CancellationToken ct, NpgsqlTransaction? tx = null)
    {
        var list = await ExportsAsync(c, tx, "where company_id = $1 and event_set_key = $2", ct, companyId, setKey).ConfigureAwait(false);
        return list.Count > 0 ? list[0] : null;
    }

    private static async Task<List<JournalExportView>> ExportsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string tail, CancellationToken ct, params object?[] values)
    {
        var list = new List<JournalExportView>();
        await using var q = IdentityDb.Command(c, tx, $"""
            select id, company_id, format, period_from, period_to, event_count, coalesce(line_count, 0), coalesce(total_debit, 0), coalesce(currency_code, ''), checksum, file_id, status, created_by, created_at
            from itg.journal_exports {tail}
            """, values);
        await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new JournalExportView(r.GetGuid(0), r.GetGuid(1), r.GetString(2), DateOnly.FromDateTime(r.GetDateTime(3)), DateOnly.FromDateTime(r.GetDateTime(4)), r.GetInt32(5), r.GetInt32(6), r.GetDecimal(7),
                r.GetString(8).Trim(), r.IsDBNull(9) ? null : r.GetString(9), r.GetGuid(10), r.GetString(11), r.GetGuid(12), r.GetFieldValue<DateTimeOffset>(13), false));
        }

        return list;
    }

    private Task<int> LogAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, Guid company, string action, Guid actor, DateTimeOffset now, IReadOnlyList<(string Field, object? Before, object? After)> changes, CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var (field, before, after) in changes)
        {
            var node = new JsonObject { ["field"] = field };
            if (before is not null)
            {
                node["before"] = JsonValue.Create(Convert.ToString(before, CultureInfo.InvariantCulture));
            }

            node["after"] = after is null ? null : JsonValue.Create(Convert.ToString(after, CultureInfo.InvariantCulture));
            array.Add(node);
        }

        return AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, actor, audit.ActorKind, JournalCodes.OwnerType, id, company, action, array, null, audit.CorrelationId, audit.IpAddress, audit.Source, actor)], ct);
    }
}
