using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Texts;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Texts;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Org;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Texts;

/// <summary>
/// Translation of master data names (S1.74c, FR-KRN-LOC-05, R-1709). The tables are those the modules registered, so no name from a request ever reaches SQL; names
/// apply to every company, so both permissions must be held for all companies. A change writes the change log. Missing names fall back to the customer's fallback
/// language on screen (<c>loc.language.fallback</c>).
/// </summary>
public sealed class TranslationService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller, ISettings settings, ITabularFiles files,
    IEnumerable<TranslatableTable> registered) : ITranslationService
{
    public const string UnknownTable = "errors.translation.table_unknown";
    public const string UnknownLanguage = "errors.translation.language_unknown";
    public const string TooLong = "errors.translation.too_long";
    public const string UnknownRow = "errors.translation.row_unknown";
    public const string BadFile = "errors.translation.file";

    private const int MaxLength = 200;
    private const int MaxImportRows = 20000;
    private const long MaxImportBytes = 4 * 1024 * 1024;

    private readonly IReadOnlyDictionary<string, TranslatableTable> _tables = registered.ToDictionary(t => t.Code, StringComparer.Ordinal);

    private async Task<bool> MayAsync(string permission, CancellationToken ct) => await caller.CoversCompanyAsync(permission, null, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> LanguagesAsync(CancellationToken ct)
    {
        var value = (await settings.GetAsync(KernelSettingKeys.LocLanguagesEnabled, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        var enabled = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(x => x.GetString()).OfType<string>() : ["en", "ur"];
        return [.. enabled.Where(l => l != "en")];
    }

    private static string Live(TranslatableTable t) => t.SoftDeleted ? " where not is_deleted" : string.Empty;

    public async Task<IReadOnlyList<TranslationTableView>?> TablesAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(TranslationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var languages = await LanguagesAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var views = new List<TranslationTableView>();
        foreach (var t in _tables.Values.OrderBy(t => t.Code, StringComparer.Ordinal))
        {
            var missing = string.Concat(languages.Select((_, i) => $", count(*) filter (where coalesce({t.Column}->>${i + 1}, '') = '')"));
            await using var command = IdentityDb.Command(c, null, $"select count(*){missing} from {t.Code}{Live(t)}", [.. languages.Cast<object?>()]);
            await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await r.ReadAsync(cancellationToken).ConfigureAwait(false);
            views.Add(new TranslationTableView(t.Code, (int)r.GetInt64(0), languages.Select((l, i) => (l, (int)r.GetInt64(i + 1))).ToDictionary(x => x.l, x => x.Item2)));
        }

        return views;
    }

    public async Task<(AccessResult Result, TranslationPage? Page)> RowsAsync(string table, string? missing, int offset, int limit, CancellationToken cancellationToken)
    {
        if (!await MayAsync(TranslationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return (AccessResult.Forbidden("errors.access.forbidden"), null);
        }

        if (!_tables.TryGetValue(table, out var t))
        {
            return (AccessResult.NotFound, null);
        }

        var languages = await LanguagesAsync(cancellationToken).ConfigureAwait(false);
        if (missing is not null && !languages.Contains(missing))
        {
            return (AccessResult.Invalid(UnknownLanguage), null);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = await ReadAsync(c, null, t, missing, Math.Max(offset, 0), Math.Clamp(limit, 1, 200), cancellationToken).ConfigureAwait(false);
        var where = t.SoftDeleted ? "not is_deleted" : "true";
        var total = missing is null
            ? await IdentityDb.ScalarAsync<long>(c, null, $"select count(*) from {t.Code} where {where}", cancellationToken).ConfigureAwait(false)
            : await IdentityDb.ScalarAsync<long>(c, null, $"select count(*) from {t.Code} where {where} and coalesce({t.Column}->>$1, '') = ''", cancellationToken, missing).ConfigureAwait(false);
        return (AccessResult.Done(null), new TranslationPage(languages, rows, (int)total));
    }

    private static async Task<List<TranslationRowView>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, TranslatableTable t, string? missing, int offset, int limit, CancellationToken ct)
    {
        var where = (t.SoftDeleted ? "not is_deleted" : "true") + (missing is null ? string.Empty : $" and coalesce({t.Column}->>$3, '') = ''");
        var sql = $"select id, {t.Column}::text, row_version from {t.Code} where {where} order by {t.Column}->>'en', id offset $1 limit $2";
        await using var command = missing is null ? IdentityDb.Command(c, tx, sql, offset, limit) : IdentityDb.Command(c, tx, sql, offset, limit, missing);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TranslationRowView>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new TranslationRowView(r.GetGuid(0), JsonSerializer.Deserialize<Dictionary<string, string>>(r.IsDBNull(1) ? "{}" : r.GetString(1)) ?? [], r.GetInt64(2)));
        }

        return rows;
    }

    public async Task<AccessResult> SetAsync(string table, Guid id, TranslationChange request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await MayAsync(TranslationPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        if (!_tables.TryGetValue(table, out var t))
        {
            return AccessResult.NotFound;
        }

        if (request.RowVersion is null)
        {
            return AccessResult.Invalid(Access.AccessAdministrationService.RowVersionRequired);
        }

        var languages = await LanguagesAsync(cancellationToken).ConfigureAwait(false);
        if (Problem(request.Values, languages) is { } problem)
        {
            return AccessResult.Invalid(problem);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var found = await FindAsync(c, tx, t, id, cancellationToken).ConfigureAwait(false);
        if (found is not { } row)
        {
            return AccessResult.NotFound;
        }

        if (row.Version != request.RowVersion)
        {
            return AccessResult.Conflict(Access.AccessAdministrationService.ConcurrencyConflict);
        }

        await ApplyAsync(c, tx, t, id, row.Values, request.Values, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public async Task<(AccessResult Result, TranslationSheet? Sheet)> ExportAsync(string? table, string format, CancellationToken cancellationToken)
    {
        if (!await MayAsync(TranslationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return (AccessResult.Forbidden("errors.access.forbidden"), null);
        }

        var chosen = _tables.Values.OrderBy(t => t.Code, StringComparer.Ordinal).ToList();
        if (table is not null)
        {
            if (!_tables.TryGetValue(table, out var one))
            {
                return (AccessResult.NotFound, null);
            }

            chosen = [one];
        }

        var languages = await LanguagesAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var cells = new List<Itg.ExportCell[]>();
        foreach (var t in chosen)
        {
            foreach (var row in await ReadAsync(c, null, t, null, 0, MaxImportRows, cancellationToken).ConfigureAwait(false))
            {
                cells.Add([new(t.Code, false), new(row.Id.ToString(), false), new(row.Values.GetValueOrDefault("en"), false),
                    .. languages.Select(l => new Itg.ExportCell(row.Values.GetValueOrDefault(l), false))]);
            }
        }

        string[] headers = ["table", "id", "english", .. languages];
        var csv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var content = csv ? Itg.ExportWriters.Csv(null, headers, cells) : Itg.ExportWriters.Xlsx(null, headers, cells);
        return (AccessResult.Done(null), new TranslationSheet(content, csv ? "translations.csv" : "translations.xlsx", csv ? Itg.ExportWriters.CsvType : Itg.ExportWriters.XlsxType));
    }

    public async Task<TranslationImportResult> ImportAsync(byte[] content, string fileName, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(fileName);
        if (!await MayAsync(TranslationPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return new TranslationImportResult(AccessResult.Forbidden("errors.access.forbidden"), 0, []);
        }

        var languages = await LanguagesAsync(cancellationToken).ConfigureAwait(false);
        var read = new List<(int Row, string Table, string Id, Dictionary<string, string> Values)>();
        try
        {
            if (files.Detect(content, fileName) is not { } format)
            {
                return Refused();
            }

            using var file = files.Open(content, format, null, null, MaxImportBytes, MaxImportRows);
            var headers = file.Headers.Select(h => h.ToLowerInvariant()).ToList();
            var (tableAt, idAt) = (headers.IndexOf("table"), headers.IndexOf("id"));
            var columns = languages.Select(l => (Language: l, At: headers.IndexOf(l))).Where(x => x.At >= 0).ToList();
            if (tableAt < 0 || idAt < 0 || columns.Count == 0)
            {
                return Refused();
            }

            foreach (var (rowNo, rowCells) in file.Rows())
            {
                string Cell(int i) => i < rowCells.Length ? Unprotect(rowCells[i]?.Trim() ?? string.Empty) : string.Empty;
                var values = columns.Select(x => (x.Language, Value: Cell(x.At))).Where(x => x.Value.Length > 0).ToDictionary(x => x.Language, x => x.Value);
                read.Add((rowNo, Cell(tableAt), Cell(idAt), values));
            }
        }
        catch (TabularFileException)
        {
            return Refused();
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var problems = new List<TranslationProblem>();
        var changed = 0;
        foreach (var (row, tableCode, idText, values) in read)
        {
            if (!_tables.TryGetValue(tableCode, out var t))
            {
                problems.Add(new(row, UnknownTable));
                continue;
            }

            if (Problem(values, languages) is { } problem)
            {
                problems.Add(new(row, problem));
                continue;
            }

            if (!Guid.TryParse(idText, out var id) || await FindAsync(c, tx, t, id, cancellationToken).ConfigureAwait(false) is not { } found)
            {
                problems.Add(new(row, UnknownRow));
                continue;
            }

            if (problems.Count == 0 && await ApplyAsync(c, tx, t, id, found.Values, values, now, cancellationToken).ConfigureAwait(false))
            {
                changed++;
            }
        }

        if (problems.Count > 0)
        {
            return new TranslationImportResult(AccessResult.Invalid(BadFile), 0, problems);
        }

        if (!dryRun)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new TranslationImportResult(AccessResult.Done(null), changed, []);
    }

    private static TranslationImportResult Refused() => new(AccessResult.Invalid(BadFile), 0, []);

    /// <summary>The export writer puts an apostrophe before a text that starts like a formula; the reader takes it off again.</summary>
    private static string Unprotect(string text) => text.Length > 1 && text[0] == '\'' && text[1] is '=' or '+' or '-' or '@' ? text[1..] : text;

    private static string? Problem(IReadOnlyDictionary<string, string>? values, IReadOnlyList<string> languages) =>
        values is null || values.Keys.Any(k => !languages.Contains(k)) ? UnknownLanguage
        : values.Values.Any(v => v is null || v.Length > MaxLength) ? TooLong : null;

    private static async Task<(Dictionary<string, string> Values, long Version)?> FindAsync(NpgsqlConnection c, NpgsqlTransaction tx, TranslatableTable t, Guid id, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, $"select {t.Column}::text, row_version from {t.Code} where id = $1{(t.SoftDeleted ? " and not is_deleted" : string.Empty)} for update", id);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false)
            ? (JsonSerializer.Deserialize<Dictionary<string, string>>(r.IsDBNull(0) ? "{}" : r.GetString(0)) ?? [], r.GetInt64(1))
            : null;
    }

    /// <summary>Merges the given languages into the record's names; returns whether anything changed.</summary>
    private async Task<bool> ApplyAsync(NpgsqlConnection c, NpgsqlTransaction tx, TranslatableTable t, Guid id, Dictionary<string, string> before, IReadOnlyDictionary<string, string> values,
        DateTimeOffset now, CancellationToken ct)
    {
        var after = new Dictionary<string, string>(before);
        var changes = new List<(string Field, object? Before, object? After, bool Redacted)>();
        foreach (var (language, value) in values)
        {
            var text = value.Trim();
            var old = before.GetValueOrDefault(language);
            if (text == (old ?? string.Empty))
            {
                continue;
            }

            if (text.Length == 0)
            {
                after.Remove(language);
            }
            else
            {
                after[language] = text;
            }

            changes.Add((string.Create(CultureInfo.InvariantCulture, $"{t.Column}.{language}"), old, text.Length == 0 ? null : text, false));
        }

        if (changes.Count == 0)
        {
            return false;
        }

        await IdentityDb.ExecuteAsync(c, tx, $"update {t.Code} set {t.Column} = $2::jsonb, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
            ct, id, JsonSerializer.Serialize(after), now, actor.UserId).ConfigureAwait(false);
        await OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(t.Code, id, null, "update", now, actor.UserId, changes)], ct).ConfigureAwait(false);
        return true;
    }
}
