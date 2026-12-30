using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Packs;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// <c>statutory_table</c> (slice S1.36b, R-405; FR-HRM-POL-04, PAY-21, GHR-08): a tenant-wide statutory table version with source <c>pack</c>. Key <c>&lt;code&gt;/&lt;yyyy-MM-dd&gt;</c>
/// (the table's code and the version's first day); value <c>{"kind": slab|rate|ceiling|lookup, "description": {"en", "ur"?}, "rows": [{"seq", "lowerBound"?, "upperBound"?,
/// "fixedAmount"?, "rate"?, "key"?, "currencyCode"?}]}</c>, numbers as JSON numbers. Writing a new version ends the version of the same code in force at its start (the
/// database refuses that when a run used a later period) and writes the version whole in one transaction; a version that exists is rewritten only while it is not fixed
/// (not yet effective, no run used it: the S1.36a lock decides), else the install is refused (a correction is a new version). Retiring deletes a version only while it is not
/// fixed and gives its days back to the version before it; a fixed one is left as it is. A customer's own version is never rewritten or deleted: a company's version is
/// not touched at all, and a tenant-wide one (source tenant) in force at the pack version's start keeps its rows and its days before that start, like any earlier version
/// (the later version follows it in time; review S1.36b finding 7, CR-109 S1.36b detail o); the customer can add a newer version of their own after it. Every version
/// ended or extended is reported as an update, so the installer puts it in the change log (review S1.36b finding 4).
/// <para>No pack carries this object before a payroll and tax professional has validated its values (AS-4, R-002, R-235); the shipped packs carry none (a test scans them).
/// Within the staged release of a pack, the impact view names each version, and payroll previews its effect with <c>POST /api/hrm/pay/tax/preview</c> before installing.</para>
/// </summary>
internal sealed partial class StatutoryTablePackHandler : IPackObjectHandler
{
    public const string Refused = "errors.hrm.tax.table_pack_refused";

    private static readonly string[] Kinds = ["slab", "rate", "ceiling", "lookup"];
    private static readonly string[] RowFields = ["seq", "lowerBound", "upperBound", "fixedAmount", "rate", "key", "currencyCode"];

    public string ObjectType => TaxNames.TablePackObjectType;

    public string ModuleId => "hrm";

    public PackObjectScope Scope => PackObjectScope.Customer;

    public int Order => 40;

    public string? Validate(string key, JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Split(key) is null)
        {
            return "the key is <code>/<yyyy-MM-dd>: the table's code (lower-case letters, digits, '_', '.', '-', at most 60) and the version's first day";
        }

        if (value.Select(p => p.Key).FirstOrDefault(k => k is not ("kind" or "description" or "rows")) is { } extra)
        {
            return $"unknown field {extra}";
        }

        if (Text(value, "kind") is not { } kind || !Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return "kind is slab, rate, ceiling or lookup";
        }

        if (value["description"] is not JsonObject d || Text(d, "en") is not { Length: > 0 and <= 200 } || d.Any(p => p.Key is not ("en" or "ur") || Text(d, p.Key) is not { Length: > 0 and <= 200 }))
        {
            return "description holds texts in en (and ur) of 1 to 200 characters";
        }

        if (value["rows"] is not JsonArray rows || rows.Count is 0 or > 200)
        {
            return "rows holds 1 to 200 rows";
        }

        var seqs = new HashSet<int>();
        foreach (var node in rows)
        {
            if (node is not JsonObject row || row.Any(p => !RowFields.Contains(p.Key, StringComparer.Ordinal)))
            {
                return "each row is an object of seq, lowerBound, upperBound, fixedAmount, rate, key and currencyCode";
            }

            if (Number(row, "seq") is not { } seq || seq < 1 || seq != decimal.Truncate(seq) || !seqs.Add((int)seq))
            {
                return "each row has its own whole seq from 1";
            }

            if (Number(row, "lowerBound") is { } lo && Number(row, "upperBound") is { } up && lo >= up)
            {
                return $"row {seq}: the lower bound is below the upper bound";
            }

            if (Number(row, "fixedAmount") is null && Number(row, "rate") is null)
            {
                return $"row {seq}: a fixed amount or a rate";
            }

            foreach (var name in new[] { "lowerBound", "upperBound", "fixedAmount", "rate" })
            {
                if (row[name] is not null && Number(row, name) is null)
                {
                    return $"row {seq}: {name} is a number";
                }

                if (!TaxDeclarationRules.Fits(Number(row, name), name == "rate" ? TaxDeclarationRules.RatePlaces : TaxDeclarationRules.AmountPlaces))
                {
                    return $"row {seq}: {name} has more places than the column keeps";
                }
            }

            if (row["currencyCode"] is not null && (Text(row, "currencyCode") is not { Length: 3 } c || !c.All(char.IsAsciiLetterUpper)))
            {
                return $"row {seq}: currencyCode is three capital letters";
            }

            if (row["key"] is not null && Text(row, "key") is not { Length: > 0 and <= 40 })
            {
                return $"row {seq}: key has 1 to 40 characters";
            }
        }

        return StatutoryTableChecks.Overlap(Lines(rows)) is { } twice ? $"row {twice.Seq}: it covers amounts another row covers too"
            : StatutoryTableChecks.SecondCurrency(Lines(rows)) is { } other ? $"row {other.Seq}: it is in another currency than the table" : null;
    }

    /// <summary>G24 (R-3857): gaps between bands and rates above 1, named in the preview and to the approver; they never stop a pack.</summary>
    public IReadOnlyList<PackObjectWarning> Warnings(string key, JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return [.. StatutoryTableChecks.Warnings(Text(value, "kind")!, Lines((JsonArray)value["rows"]!)).Select(w => new PackObjectWarning(w.TextKey, w.Value))];
    }

    private static List<TableLine> Lines(JsonArray rows) =>
        [.. rows.OfType<JsonObject>().Select(r => new TableLine((int)Number(r, "seq")!.Value, Number(r, "lowerBound"), Number(r, "upperBound"), Number(r, "rate"), Text(r, "key"), Text(r, "currencyCode"))).OrderBy(l => l.Seq)];

    public JsonObject Normalize(JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var description = (JsonObject)value["description"]!;
        return Shape(Text(value, "kind")!, Text(description, "en")!, Text(description, "ur"),
            ((JsonArray)value["rows"]!).OfType<JsonObject>().Select(r => new Row((int)Number(r, "seq")!.Value, Number(r, "lowerBound"), Number(r, "upperBound"), Number(r, "fixedAmount"), Number(r, "rate"), Text(r, "key"), Text(r, "currencyCode"))));
    }

    public async Task<PackObjectState?> ReadAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (code, from) = Split(key) ?? throw new PackObjectRefusedException(Refused, key);
        Guid id;
        string kind, en;
        string? ur;
        await using (var head = Command(context, """
            select id, kind, description_i18n ->> 'en', description_i18n ->> 'ur' from hrm.statutory_tables
            where code = $1 and company_id is null and source = 'pack' and valid_from = $2 for update
            """, code, from))
        await using (var reader = await head.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            (id, kind, en, ur) = (reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
        }

        var rows = new List<Row>();
        await using (var read = Command(context, "select seq, lower_bound, upper_bound, fixed_amount, rate, key, currency_code from hrm.statutory_table_rows where table_id = $1 order by seq", id))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new Row(reader.GetInt32(0), D(reader, 1), D(reader, 2), D(reader, 3), D(reader, 4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }

        return new PackObjectState(Shape(kind, en, ur, rows), "hrm.statutory_tables", id);

        static decimal? D(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
    }

    public async Task<IReadOnlyList<PackObjectChange>> WriteAsync(PackObjectContext context, string key, JsonObject value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(value);
        var ct = cancellationToken;
        var (code, from) = Split(key) ?? throw new PackObjectRefusedException(Refused, key);
        var after = Normalize(value);
        var current = await ReadAsync(context, key, ct).ConfigureAwait(false);
        if (current is not null && JsonNode.DeepEquals(current.Value, after))
        {
            return [];
        }

        try
        {
            if (current is not null)
            {
                if (await FixedAsync(context, current.EntityId, ct).ConfigureAwait(false) is { } reason)
                {
                    throw new PackObjectRefusedException(TaxTableWriter.Fixed, $"statutory table {key}: the version is fixed ({reason}); a correction is a new version");
                }

                await ExecAsync(context, "delete from hrm.statutory_table_rows where table_id = $1", ct, current.EntityId).ConfigureAwait(false);
                await ExecAsync(context, """
                    update hrm.statutory_tables set kind = $2, description_i18n = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                    """, ct, current.EntityId, Text(after, "kind"), after["description"], context.Now, context.ActorUserId).ConfigureAwait(false);
                await RowsAsync(context, current.EntityId, after, ct).ConfigureAwait(false);
                return [new PackObjectChange("hrm.statutory_tables", current.EntityId, null, "update", current.Value.DeepClone().AsObject(), after)];
            }

            if (await ScalarAsync(context, "select exists (select 1 from hrm.statutory_tables where code = $1 and company_id is null and valid_from >= $2)", ct, code, from).ConfigureAwait(false) is true)
            {
                throw new PackObjectRefusedException(TaxTableWriter.Overlap, $"statutory table {key}: a tenant-wide version of {code} starts on or after {from:yyyy-MM-dd}");
            }

            var ended = await EndsAsync(context, """
                update hrm.statutory_tables t set valid_to = $2, updated_at = $3, updated_by = $4, row_version = t.row_version + 1
                from hrm.statutory_tables o
                where o.id = t.id and t.code = $1 and t.company_id is null and t.valid_from < $2 and (t.valid_to is null or t.valid_to > $2)
                returning t.id, o.valid_to, t.valid_to
                """, ct, code, from, context.Now, context.ActorUserId).ConfigureAwait(false);
            var id = Guid.CreateVersion7(context.Now);
            await ExecAsync(context, """
                insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                values ($1, $2, null, 'pack', $3, $4, $5, $6, $7, $6, $7)
                """, ct, id, code, Text(after, "kind"), after["description"], from, context.Now, context.ActorUserId).ConfigureAwait(false);
            await RowsAsync(context, id, after, ct).ConfigureAwait(false);
            return [.. ended, new PackObjectChange("hrm.statutory_tables", id, null, "create", null, after)];
        }
        catch (PostgresException pg) when (pg.SqlState is "23514" or "23P01" or "23505")
        {
            throw new PackObjectRefusedException(pg.ConstraintName == "ck_statutory_table_fixed" ? TaxTableWriter.Fixed : TaxTableWriter.Overlap, $"statutory table {key}: {pg.MessageText}");
        }
    }

    public async Task<IReadOnlyList<PackObjectChange>> RetireAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = cancellationToken;
        var current = await ReadAsync(context, key, ct).ConfigureAwait(false);
        if (current is null || await FixedAsync(context, current.EntityId, ct).ConfigureAwait(false) is not null)
        {
            return []; // gone already, or fixed: a version in force or used stays (FR-XM-05)
        }

        var (code, from) = Split(key)!.Value;
        await ExecAsync(context, "delete from hrm.statutory_table_rows where table_id = $1", ct, current.EntityId).ConfigureAwait(false);
        await ExecAsync(context, "delete from hrm.statutory_tables where id = $1", ct, current.EntityId).ConfigureAwait(false);
        var extended = await EndsAsync(context, """
            update hrm.statutory_tables t set valid_to = (select min(n.valid_from) from hrm.statutory_tables n where n.code = $1 and n.company_id is null and n.valid_from > $2),
                   updated_at = $3, updated_by = $4, row_version = t.row_version + 1
            from hrm.statutory_tables o
            where o.id = t.id and t.code = $1 and t.company_id is null and t.valid_to = $2
            returning t.id, o.valid_to, t.valid_to
            """, ct, code, from, context.Now, context.ActorUserId).ConfigureAwait(false);
        return [new PackObjectChange("hrm.statutory_tables", current.EntityId, null, "delete", current.Value.DeepClone().AsObject(), null), .. extended];
    }

    // ------------------------------------------------------------------ parts

    private sealed record Row(int Seq, decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate, string? Key, string? Currency);

    private static JsonObject Shape(string kind, string en, string? ur, IEnumerable<Row> rows)
    {
        var description = new JsonObject { ["en"] = en };
        if (ur is not null)
        {
            description["ur"] = ur;
        }

        var array = new JsonArray();
        foreach (var r in rows.OrderBy(r => r.Seq))
        {
            var o = new JsonObject { ["seq"] = r.Seq };
            Put(o, "lowerBound", r.Lower);
            Put(o, "upperBound", r.Upper);
            Put(o, "fixedAmount", r.Fixed);
            Put(o, "rate", r.Rate);
            if (r.Key is not null)
            {
                o["key"] = r.Key;
            }

            if (r.Currency is not null)
            {
                o["currencyCode"] = r.Currency;
            }

            array.Add(o);
        }

        return new JsonObject { ["kind"] = kind, ["description"] = description, ["rows"] = array };

        // A number in one written form whatever its scale (the database keeps 4 or 10 places), so a value read back hashes as written.
        static void Put(JsonObject o, string name, decimal? v)
        {
            if (v is { } d)
            {
                o[name] = JsonValue.Create(decimal.Parse((d / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            }
        }
    }

    private static async Task RowsAsync(PackObjectContext context, Guid table, JsonObject value, CancellationToken ct)
    {
        foreach (var row in ((JsonArray)value["rows"]!).OfType<JsonObject>())
        {
            await ExecAsync(context, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, currency_code, rate, key, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, '{}'::jsonb, $10, $11, $10, $11)
                """, ct, Guid.CreateVersion7(context.Now), table, (int)Number(row, "seq")!.Value, Number(row, "lowerBound"), Number(row, "upperBound"), Number(row, "fixedAmount"),
                Text(row, "currencyCode"), Number(row, "rate"), Text(row, "key"), context.Now, context.ActorUserId).ConfigureAwait(false);
        }
    }

    private static async Task<string?> FixedAsync(PackObjectContext context, Guid table, CancellationToken ct) =>
        await ScalarAsync(context, "select hrm.statutory_table_fixed_reason($1)", ct, table).ConfigureAwait(false) as string;

    private static (string Code, DateOnly From)? Split(string key)
    {
        var slash = key.LastIndexOf('/');
        return slash > 0 && CodeShape().IsMatch(key[..slash])
            && DateOnly.TryParseExact(key[(slash + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            ? (key[..slash], from)
            : null;
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // A JSON number of any written form (a value built in memory may hold an int or a decimal) as a decimal; null when absent or not a number.
    private static decimal? Number(JsonObject o, string name) =>
        o[name] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
        && decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

#pragma warning disable CA2100 // constant SQL text; every value is a parameter
    private static NpgsqlCommand Command(PackObjectContext context, string sql, params object?[] values)
    {
        var text = context.ReadOnly ? sql.Replace(" for update", string.Empty, StringComparison.Ordinal) : sql;
        var command = new NpgsqlCommand(text, (NpgsqlConnection)context.Connection, (NpgsqlTransaction)context.Transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(value is JsonNode node
                ? new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = node.ToJsonString() }
                : value is null ? new NpgsqlParameter { Value = DBNull.Value } : new NpgsqlParameter { Value = value });
        }

        return command;
    }
#pragma warning restore CA2100

    private static async Task ExecAsync(PackObjectContext context, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = Command(context, sql, values);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Runs an update of <c>valid_to</c> that returns each row's id, old and new end, and reports each as an update of the version (review S1.36b finding 4).</summary>
    private static async Task<List<PackObjectChange>> EndsAsync(PackObjectContext context, string sql, CancellationToken ct, params object?[] values)
    {
        var changes = new List<PackObjectChange>();
        await using var command = Command(context, sql, values);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            changes.Add(new PackObjectChange("hrm.statutory_tables", r.GetGuid(0), null, "update", new JsonObject { ["validTo"] = End(r, 1) }, new JsonObject { ["validTo"] = End(r, 2) }));
        }

        return changes;

        static JsonNode? End(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetFieldValue<DateOnly>(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static async Task<object?> ScalarAsync(PackObjectContext context, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = Command(context, sql, values);
        var v = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is DBNull ? null : v;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();
}
