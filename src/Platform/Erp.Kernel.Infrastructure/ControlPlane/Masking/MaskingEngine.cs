using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.ControlPlane.Masking;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.ControlPlane.Masking;

/// <summary>What one masking pass works with (slice S1.63b, Build item 7).</summary>
/// <param name="Profiles">The masking profile of every module (the latest recorded version of each).</param>
/// <param name="InstalledModules">Modules installed in the copy: tables of a profile whose module is not installed are skipped.</param>
/// <param name="Classification">Every table with its field classes (the modules' audit catalogues): a personal or restricted column without a rule stops the pass.</param>
/// <param name="ProductionKey">Production's field key: only to read the values the encrypted strategies mask or re-encrypt; never written with.</param>
/// <param name="CopyKey">The copy's own field key (never production's, finding 6).</param>
/// <param name="CopyFileKey">The copy's own file key.</param>
/// <param name="Files">The file store; the copy's placeholder contents go under its own prefix.</param>
/// <param name="CopyCode">The copy's runtime code (<c>code-uat</c>), whose file prefix the placeholders get.</param>
public sealed record MaskingInputs(
    IReadOnlyList<MaskingProfile> Profiles,
    IReadOnlyCollection<string> InstalledModules,
    IEnumerable<AuditedTable> Classification,
    IFieldEncryptor ProductionKey,
    IFieldEncryptor CopyKey,
    byte[] CopyFileKey,
    IFileStore? Files,
    string CopyCode);

/// <summary>Rows changed in one table (no value, ever).</summary>
public sealed record MaskingTableCount(string Table, string Action, long Rows);

/// <summary>
/// The verification report of a masking pass (Build item 7): rows changed per table, files replaced, and the scan for production values: how many of the
/// originals were sampled (as SHA-256 hashes, kept in memory only), how many tables were searched and where a sampled value was still found (table and column,
/// never the value). A pass that finds one fails.
/// </summary>
public sealed record MaskingReport(
    IReadOnlyList<MaskingTableCount> Tables,
    int FilesReplaced,
    int SampledValues,
    int TablesScanned,
    IReadOnlyList<string> PartlyScanned,
    IReadOnlyList<string> Found,
    string ProfileVersions);

/// <summary>A masking pass that cannot run or did not succeed; the copy is not served (fails closed).</summary>
public sealed class MaskingRefusedException(IReadOnlyList<string> problems)
    : InvalidOperationException("The copy was not masked: " + string.Join("; ", problems.Take(20)) + (problems.Count > 20 ? $" (and {problems.Count - 20} more)" : string.Empty))
{
    public IReadOnlyList<string> Problems { get; } = problems;

    /// <summary>True when the search after the masking found a value of a real person (G31); false when the masking did not start, for want of a rule.</summary>
    public bool Found { get; init; }

    /// <summary>The tables and columns the problems are about, for the console; a value is never part of a problem.</summary>
    public IReadOnlyList<string> Places => [.. Problems.Select(p => p.Split(": ", 2)[0]).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// Masks a restored copy of a customer database before it is ever served (slice S1.63b, Build item 7, FR-KRN-TEN-05). Runs as the cluster administrator with
/// triggers held off (<c>session_replication_role = replica</c>: the append-only and immutability rules guard the customer's real records, not a copy being
/// made), in one transaction. Before anything is changed the profiles are checked against the copy: every column the classification marks personal or
/// restricted and every binary column (a ciphertext under production's key, a keyed hash or a secret) needs a rule, every rule must name a column that exists,
/// and "emptied" needs a column that may be empty; otherwise nothing is done (fails closed). After the pass a sample of the originals' hashes is searched for in
/// every text and json column of every table; one hit fails the pass. In a column that holds nobody's data (<see cref="NobodyColumns"/>, or a column the database limits to fixed words)
/// one word of a person's name is no hit, because names of things share such words (G31, line A38); every other kind of value is one everywhere.
/// </summary>
public sealed class MaskingEngine
{
    /// <summary>Rows read and written per round trip.</summary>
    public const int BatchSize = 2_000;

    /// <summary>Originals sampled for the scan (hashes only).</summary>
    public const int SampleSize = 2_000;

    /// <summary>Rows of one table the scan reads at most (a larger table is reported as partly scanned).</summary>
    public const long ScanRowLimit = 2_000_000;

    /// <summary>The longest one statement of the pass may take (S1.76c, R-1815): whole tables are read, so it grows with the customer. The connection handed over must allow it.</summary>
    public const int StatementSeconds = 3_600;

    // Every schema of the copy is read except the server's own (pg_*, information_schema; review M1, R-759): a module added later, or a helper schema, is
    // checked and scanned without a change here.

    private readonly MaskingValues _values;

    /// <summary>What the json rules derive their dates and digits from: random letters and digits of this pass, never kept (the copy's secret itself is never sent to the database).</summary>
    private readonly string _salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly Reservoir _sample = new();

    /// <summary>Two neighbouring words of one person's name, for the columns where one word says nothing.</summary>
    private readonly Reservoir _pairs = new();

    public MaskingEngine(byte[] secret) => _values = new MaskingValues(secret);

    /// <summary>One column; <c>FixedWords</c>: the database itself limits it to a list of words (a status, a kind), so no name can stand there.</summary>
    private sealed record ColumnInfo(string Table, string Column, string Type, bool Nullable, bool Generated, bool FixedWords);

    /// <summary>How the search judges a person's name in a column.</summary>
    private enum NameSearch
    {
        /// <summary>Every word of a name by itself: the column of nobody's decision.</summary>
        Words,

        /// <summary>Two neighbouring words of a name.</summary>
        Pairs,

        /// <summary>Names are not compared.</summary>
        None,
    }

    private sealed record ForeignKey(string Table, IReadOnlyList<(string Column, bool Nullable)> Columns, string Target);

    // ------------------------------------------------------------------ the check before the pass

    /// <summary>Everything that stops the pass (empty: it may run). Reads the copy only.</summary>
    public static async Task<IReadOnlyList<string>> CoverageProblemsAsync(NpgsqlConnection copy, MaskingInputs inputs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(inputs);
        var columns = await ColumnsAsync(copy, cancellationToken).ConfigureAwait(false);
        var keys = await ForeignKeysAsync(copy, cancellationToken).ConfigureAwait(false);
        return Coverage(inputs, columns, keys).Problems;
    }

    private static (IReadOnlyList<string> Problems, Dictionary<string, TableRule> Rules) Coverage(MaskingInputs inputs, IReadOnlyList<ColumnInfo> columns, IReadOnlyList<ForeignKey> keys)
    {
        var problems = new List<string>();
        var byTable = columns.GroupBy(c => c.Table, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Column, StringComparer.Ordinal), StringComparer.Ordinal);
        var rules = new Dictionary<string, TableRule>(StringComparer.Ordinal);
        foreach (var profile in inputs.Profiles)
        {
            problems.AddRange(profile.Problems());
            foreach (var table in profile.Tables)
            {
                if (!rules.TryAdd(table.Table, table))
                {
                    problems.Add($"{table.Table}: has rules in more than one profile");
                    continue;
                }

                if (!byTable.TryGetValue(table.Table, out var present))
                {
                    if (inputs.InstalledModules.Contains(profile.Module, StringComparer.Ordinal))
                    {
                        problems.Add($"{table.Table}: the profile names a table the copy does not have");
                    }

                    rules.Remove(table.Table);
                    continue;
                }

                foreach (var rule in table.Columns)
                {
                    if (!present.TryGetValue(rule.Column, out var info))
                    {
                        problems.Add($"{table.Table}.{rule.Column}: the profile names a column the copy does not have");
                        continue;
                    }

                    if (info.Generated && rule.Strategy is not (MaskingStrategies.Keep or MaskingStrategies.Derived))
                    {
                        problems.Add($"{table.Table}.{rule.Column}: a generated column is worked out by the database, not masked");
                    }

                    if (rule.Strategy == MaskingStrategies.Null && !info.Nullable)
                    {
                        problems.Add($"{table.Table}.{rule.Column}: emptied, but the column may not be empty");
                    }

                    if (rule.When is { } when && !present.ContainsKey(when.Column))
                    {
                        problems.Add($"{table.Table}.{rule.Column}: when names {when.Column}, which the copy does not have");
                    }
                }

                if (table.Except is { } except && (!present.TryGetValue(except, out var flag) || flag.Type != "boolean"))
                {
                    problems.Add($"{table.Table}: except names {except}, which is not a yes-or-no column of the table");
                }

                var masks = table.Columns.Any(c => c.Strategy is not (MaskingStrategies.Keep or MaskingStrategies.Derived));
                if (!table.Clears && (masks || table.Files) && !present.ContainsKey("id"))
                {
                    problems.Add($"{table.Table}: a masked table needs its id column");
                }
            }
        }

        // G31 (A38): the lists of columns that hold nobody's data name columns that exist, and never one that holds somebody's.
        foreach (var profile in inputs.Profiles.Where(p => inputs.InstalledModules.Contains(p.Module, StringComparer.Ordinal)))
        {
            foreach (var entry in profile.Nobody.Things.Concat(profile.Nobody.Businesses))
            {
                var named = columns.Where(c => NobodyColumns.Names(entry, c.Table, c.Column)).ToList();
                if (named.Count == 0)
                {
                    problems.Add($"{entry}: said to hold nobody's data, but the copy has no such column");
                }

                if (!entry.StartsWith('*') && named.Any(c => rules.TryGetValue(c.Table, out var r) && r.Columns.Any(x => x.Column == c.Column && x.Strategy != MaskingStrategies.Keep && x.When is null)))
                {
                    problems.Add($"{entry}: said to hold nobody's data, but it has a masking rule");
                }
            }
        }

        bool Covered(string table, string column) =>
            rules.TryGetValue(table, out var rule) && (rule.Clears || rule.Columns.Any(c => c.Column == column));

        // Fail closed (finding 6): a classed column or a binary column without a rule stops the pass.
        foreach (var audited in inputs.Classification)
        {
            if (!byTable.TryGetValue(audited.Table, out var present) || audited.FieldClasses is null)
            {
                continue;
            }

            foreach (var (column, fieldClass) in audited.FieldClasses)
            {
                if (fieldClass is "personal" or "restricted" && present.ContainsKey(column) && !Covered(audited.Table, column))
                {
                    problems.Add($"{audited.Table}.{column}: classed {fieldClass}, but no masking rule covers it");
                }
            }
        }

        foreach (var column in columns.Where(c => c.Type == "bytea" && !Covered(c.Table, c.Column)))
        {
            problems.Add($"{column.Table}.{column.Column}: a binary value (ciphertext, keyed hash or secret) without a masking rule");
        }

        // Review H1 (R-759): the customer's own custom fields have no class, and an event table copies people's values into its payloads.
        foreach (var column in columns.Where(c => c.Column == "custom" && c.Type == "jsonb" && !Covered(c.Table, c.Column)))
        {
            problems.Add($"{column.Table}.custom: the customer's custom fields without a masking rule");
        }

        // Re-review N1 (R-759): a free-text note, reason, comment, description, details or feedback on a table that locates a person is written about that
        // person in people's own words; it has no class, so it is decided here (a rule, `keep` included, is the decision). Slice S1.63c (R-846, the part b
        // reviewer's note): a table that reaches a person only through another table (hrm.pay_result_reversals through hrm.pay_results) is about that person too.
        var aboutPeople = PersonTables(byTable, keys);
        foreach (var column in columns.Where(c => FreeText(c) && aboutPeople.Contains(c.Table) && !Covered(c.Table, c.Column)))
        {
            problems.Add($"{column.Table}.{column.Column}: free text on a table about a person without a masking rule");
        }

        foreach (var table in columns.Select(c => c.Table).Distinct(StringComparer.Ordinal).Where(t => t.EndsWith(".outbox_messages", StringComparison.Ordinal) && !rules.ContainsKey(t)))
        {
            problems.Add($"{table}: event payloads without a masking rule");
        }

        // Review M1 (R-759): a module whose tables are in the copy has a profile.
        foreach (var module in inputs.InstalledModules.Where(m => !inputs.Profiles.Any(p => p.Module == m)))
        {
            problems.Add($"module {module}: installed but has no masking profile");
        }

        // A row that stays may not point at a cleared one unless the pointer can be emptied.
        foreach (var key in keys.Where(k => rules.TryGetValue(k.Target, out var t) && t.Clears && !(rules.TryGetValue(k.Table, out var s) && s.Clears)))
        {
            if (!key.Columns.Any(c => c.Nullable && c.Column != "company_id"))
            {
                problems.Add($"{key.Table}: points at the cleared table {key.Target} with a key that cannot be emptied; clear it too");
            }
        }

        return (problems, rules);
    }

    private static readonly string[] FreeTextWords = ["note", "notes", "reason", "comment", "comments", "description", "details", "feedback"];

    /// <summary>A text or json column named, or ending in, one of the free-text words (re-review N1).</summary>
    private static bool FreeText(ColumnInfo column) =>
        (column.Type is "text" or "jsonb" or "json" || column.Type.StartsWith("character varying", StringComparison.Ordinal))
        &&FreeTextWords.Any(w => column.Column == w || column.Column.EndsWith("_" + w, StringComparison.Ordinal));

    /// <summary>The tables that are a person, an employment, a user or a candidate.</summary>
    private static readonly string[] PersonRecords = ["hrm.persons", "hrm.employments", "hrm.candidates", "iam.users"];

    /// <summary>
    /// The tables about a person (slice S1.63c, R-846): the person records, every table that points at one by a subject column (<see cref="LocatesPerson"/>), and,
    /// repeatedly, every table with a foreign key to a table already found, except a key to <c>iam.users</c> (a "decided by" or "approved by" pointer names who
    /// acted, not whom the row is about; a subject user column is caught by its name).
    /// </summary>
    private static HashSet<string> PersonTables(Dictionary<string, Dictionary<string, ColumnInfo>> byTable, IReadOnlyList<ForeignKey> keys)
    {
        var found = byTable.Where(t => LocatesPerson(t.Value) || PersonRecords.Contains(t.Key, StringComparer.Ordinal)).Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        bool grew;
        do
        {
            grew = false;
            foreach (var key in keys.Where(k => k.Target != "iam.users" && found.Contains(k.Target) && !found.Contains(k.Table)))
            {
                grew |= found.Add(key.Table);
            }
        }
        while (grew);
        return found;
    }

    /// <summary>A table that points at a person, an employment, a user or a candidate (re-review N1).</summary>
    private static bool LocatesPerson(Dictionary<string, ColumnInfo> table) =>
        table.Keys.Any(c => c is "person_id" or "employment_id" or "user_id" or "candidate_id"
            || c.EndsWith("_person_id", StringComparison.Ordinal) || c.EndsWith("_employment_id", StringComparison.Ordinal)
            || c.EndsWith("_user_id", StringComparison.Ordinal) || c.EndsWith("_candidate_id", StringComparison.Ordinal));

    // ------------------------------------------------------------------ the pass

    /// <summary>Checks, masks, replaces the files and scans, in one transaction of <paramref name="copy"/> (the cluster administrator's connection to the copy).</summary>
    public async Task<MaskingReport> RunAsync(NpgsqlConnection copy, MaskingInputs inputs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(inputs);
        if (copy.CommandTimeout is > 0 and < StatementSeconds)
        {
            throw new InvalidOperationException($"The masking needs a connection that allows {StatementSeconds} seconds for a statement; this one allows {copy.CommandTimeout}.");
        }

        var columns = await ColumnsAsync(copy, cancellationToken).ConfigureAwait(false);
        var keys = await ForeignKeysAsync(copy, cancellationToken).ConfigureAwait(false);
        var (problems, rules) = Coverage(inputs, columns, keys);
        if (problems.Count > 0)
        {
            throw new MaskingRefusedException(problems);
        }

        var byTable = columns.GroupBy(c => c.Table, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Column, StringComparer.Ordinal), StringComparer.Ordinal);
        var counts = new List<MaskingTableCount>();
        var files = 0;
        await using var tx = await copy.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(copy, tx, "set local session_replication_role = replica", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(copy, tx, JsonTextFunction, cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(copy, tx, JsonKeysFunction, cancellationToken).ConfigureAwait(false);

        foreach (var table in rules.Values.Where(t => t.Clears).OrderBy(t => t.Table, StringComparer.Ordinal))
        {
            var rows = await Sql.ExecuteAsync(copy, tx, $"delete from {Qualified(table.Table)}", cancellationToken).ConfigureAwait(false);
            counts.Add(new MaskingTableCount(table.Table, MaskingStrategies.Clear, rows));
        }

        foreach (var key in keys.Where(k => rules.TryGetValue(k.Target, out var t) && t.Clears && !(rules.TryGetValue(k.Table, out var s) && s.Clears)))
        {
            foreach (var (column, _) in key.Columns.Where(c => c.Nullable && c.Column != "company_id"))
            {
                var rows = await Sql.ExecuteAsync(copy, tx, $"update {Qualified(key.Table)} set {Sql.Identifier(column)} = null where {Sql.Identifier(column)} is not null", cancellationToken).ConfigureAwait(false);
                if (rows > 0)
                {
                    counts.Add(new MaskingTableCount(key.Table + "." + column, "unlinked", rows));
                }
            }
        }

        foreach (var table in rules.Values.Where(t => !t.Clears).OrderBy(t => t.Table, StringComparer.Ordinal))
        {
            var present = byTable[table.Table];
            var changed = await MaskRowsAsync(copy, tx, table, present, inputs, cancellationToken).ConfigureAwait(false);
            changed += await MaskSetBasedAsync(copy, tx, table, present, cancellationToken).ConfigureAwait(false);
            if (table.Shipped)
            {
                changed += await ShippedTextsAsync(copy, tx, table.Table, cancellationToken).ConfigureAwait(false);
            }

            if (table.Files)
            {
                var replaced = await ReplaceFilesAsync(copy, tx, table, inputs, cancellationToken).ConfigureAwait(false);
                files += replaced;
            }

            if (changed > 0)
            {
                counts.Add(new MaskingTableCount(table.Table, MaskingStrategies.Mask, changed));
            }
        }

        var unscanned = rules.Values.Where(t => !t.Scan).Select(t => t.Table).ToHashSet(StringComparer.Ordinal);
        var classed = inputs.Classification.Where(t => t.FieldClasses is not null)
            .SelectMany(t => t.FieldClasses!.Where(f => f.Value is "personal" or "restricted").Select(f => t.Table + "." + f.Key)).ToHashSet(StringComparer.Ordinal);
        var (scanned, partly, found) = await ScanAsync(copy, tx, [.. columns.Where(c => !unscanned.Contains(c.Table))], c => Search(c, inputs.Profiles, rules, classed), cancellationToken).ConfigureAwait(false);
        var report = new MaskingReport(counts, files, _sample.Items.Count, scanned, partly, found,
            string.Join(',', inputs.Profiles.OrderBy(p => p.Module, StringComparer.Ordinal).Select(p => $"{p.Module}:{p.Version.ToString(CultureInfo.InvariantCulture)}")));
        if (found.Count > 0)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw new MaskingRefusedException([.. found.Select(f => f + ": a production value is still present after masking")]) { Found = true };
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>The strategies worked out row by row (they read the original): names, addresses, identifiers, encrypted values, dates, file names.</summary>
    private async Task<long> MaskRowsAsync(NpgsqlConnection c, NpgsqlTransaction tx, TableRule table, IReadOnlyDictionary<string, ColumnInfo> present, MaskingInputs inputs, CancellationToken ct)
    {
        var rowRules = table.Columns.Where(r => RowStrategies.Contains(r.Strategy)).ToList();
        if (rowRules.Count == 0)
        {
            return 0;
        }

        // Read: the masked columns and every column an index template names.
        var read = rowRules.Select(r => r.Column)
            .Concat(rowRules.Where(r => r.Index is not null).SelectMany(r => TemplateColumns(r.Index!.Input)))
            .Distinct(StringComparer.Ordinal).Where(n => n != "id").ToList();

        // Written: the masked columns, their last-four and index columns.
        var written = rowRules.SelectMany(r => new[] { r.Column, r.Last4, r.Index?.Column }).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var except = table.Except is { } x ? $" and not coalesce({Sql.Identifier(x)}, false)" : string.Empty;
        var select = $"select id, {string.Join(", ", read.Select(Sql.Identifier))} from {Qualified(table.Table)} where ($1::uuid is null or id > $1){except} order by id limit {BatchSize.ToString(CultureInfo.InvariantCulture)}";
        var update = $"update {Qualified(table.Table)} t set {string.Join(", ", written.Select((w, i) => $"{Sql.Identifier(w)} = x.c{i.ToString(CultureInfo.InvariantCulture)}::{present[w].Type}"))} "
            + $"from unnest($1::uuid[], {string.Join(", ", written.Select((_, i) => $"${(i + 2).ToString(CultureInfo.InvariantCulture)}::text[]"))}) "
            + $"as x(id, {string.Join(", ", written.Select((_, i) => "c" + i.ToString(CultureInfo.InvariantCulture)))}) where t.id = x.id";
        long changed = 0;
        Guid? after = null;
        while (true)
        {
            var batch = new List<Dictionary<string, object?>>();
            await using (var command = Sql.Command(c, tx, select, [after]))
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = reader.GetGuid(0) };
                    for (var i = 0; i < read.Count; i++)
                    {
                        row[read[i]] = reader.IsDBNull(i + 1) ? null : reader.GetValue(i + 1);
                    }

                    batch.Add(row);
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            after = (Guid)batch[^1]["id"]!;
            var ids = new Guid[batch.Count];
            var values = written.Select(_ => new string?[batch.Count]).ToArray();
            for (var b = 0; b < batch.Count; b++)
            {
                var row = batch[b];
                ids[b] = (Guid)row["id"]!;
                var output = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var name in written)
                {
                    output[name] = Text(row.GetValueOrDefault(name), present[name].Type); // unchanged unless a rule changes it
                }

                foreach (var rule in rowRules)
                {
                    Apply(rule, row, output, inputs);
                }

                SampleNames(rowRules, row);

                for (var w = 0; w < written.Count; w++)
                {
                    values[w][b] = output[written[w]];
                }
            }

            var parameters = new List<object?> { ids };
            parameters.AddRange(values);
            await using (var command = Sql.Command(c, tx, update, [.. parameters]))
            {
                command.Parameters[0].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid;
                for (var w = 1; w < command.Parameters.Count; w++)
                {
                    command.Parameters[w].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
                }

                changed += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        return changed;
    }

    private static readonly HashSet<string> RowStrategies = new HashSet<string>(StringComparer.Ordinal)
    {
        MaskingStrategies.Name, MaskingStrategies.LocalName, MaskingStrategies.Email, MaskingStrategies.Username, MaskingStrategies.Phone, MaskingStrategies.Contact, MaskingStrategies.Shape,
        MaskingStrategies.Iban, MaskingStrategies.DateShift, MaskingStrategies.FileName, MaskingStrategies.EncryptedShape, MaskingStrategies.EncryptedIban, MaskingStrategies.Rekey,
    };

    private void Apply(ColumnRule rule, IReadOnlyDictionary<string, object?> row, Dictionary<string, string?> output, MaskingInputs inputs)
    {
        var original = row.GetValueOrDefault(rule.Column);
        if (original is null)
        {
            return; // nothing to mask; an empty value keeps its empty last-four and index
        }

        string fake;
        switch (rule.Strategy)
        {
            case MaskingStrategies.DateShift:
                var date = original switch { DateOnly d => d, DateTime dt => DateOnly.FromDateTime(dt), _ => DateOnly.Parse(original.ToString()!, CultureInfo.InvariantCulture) };
                output[rule.Column] = _values.ShiftDate(date, rule.Column).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return;
            case MaskingStrategies.EncryptedShape or MaskingStrategies.EncryptedIban or MaskingStrategies.Rekey:
                var plain = Encoding.UTF8.GetString(inputs.ProductionKey.Decrypt((byte[])original, rule.Purpose!));
                fake = rule.Strategy switch
                {
                    MaskingStrategies.Rekey => plain,
                    MaskingStrategies.EncryptedIban => Sampled(plain, _values.Iban(plain)),
                    _ => Sampled(plain, _values.Shape(plain)),
                };
                output[rule.Column] = Hex(inputs.CopyKey.Encrypt(Encoding.UTF8.GetBytes(fake), rule.Purpose!));
                break;
            default:
                var text = original.ToString()!;
                fake = rule.Strategy switch
                {
                    MaskingStrategies.Name => SampledWords(text, _values.Name(text)),
                    MaskingStrategies.LocalName => SampledWords(text, _values.LocalName(text)),
                    MaskingStrategies.Email => Sampled(text, _values.Email(text)),
                    MaskingStrategies.Username => Sampled(text, _values.Username(text)),
                    MaskingStrategies.Phone => Sampled(text, _values.Phone(text)),
                    MaskingStrategies.Contact => Sampled(text, text.Contains('@', StringComparison.Ordinal) ? _values.Email(text) : _values.Phone(text)),
                    MaskingStrategies.Iban => Sampled(text, _values.Iban(text)),
                    MaskingStrategies.FileName => _values.FileName(text),
                    _ => Sampled(text, _values.Shape(text)),
                };
                output[rule.Column] = fake;
                break;
        }

        if (rule.Last4 is { } last4)
        {
            output[last4] = MaskingValues.Last4(fake);
        }

        if (rule.Index is { } index)
        {
            var input = MaskingValues.Fill(index.Input, fake, row);
            output[index.Column] = Hex(inputs.CopyKey.BlindIndex(Encoding.UTF8.GetBytes(input), index.Purpose));
        }
    }

    /// <summary>
    /// The <see cref="MaskingStrategies.JsonText"/> rule as functions of the pass's session only (review H1): the structure and keys stay; of the text leaves an id stays, an ISO date or time is
    /// moved by the row's days, a decimal amount stays, and every other text becomes the placeholder. G31: dates move as the date columns do, all dates of one row by the same days (so a leave
    /// still ends after it starts), and a whole number of <c>fewest</c> digits or more (an identity, phone or account number written as a number) gets other digits; in the customer's own
    /// custom fields, which nothing calculates with, every number does.
    /// </summary>
    private const string JsonTextFunction = """
        create or replace function pg_temp.erp_mask_digits(v text, salt text) returns text language plpgsql immutable as $f$
        declare h bytea := sha256(convert_to(salt || v, 'UTF8')); r text := ''; ch text; d int; last int := 0;
        begin
            for i in 1..length(v) loop
                ch := substr(v, i, 1);
                if ch between '0' and '9' then
                    d := get_byte(h, i % 32) % 10;
                    if d = 0 and r in ('', '-') and i < length(v) then d := 1 + get_byte(h, (i + 7) % 32) % 9; end if;
                    r := r || d::text;
                    last := i;
                else r := r || ch; end if;
            end loop;
            if r = v and last > 0 then
                d := (substr(r, last, 1)::int + 1) % 10;
                if d = 0 and last = 1 and length(v) > 1 then d := 1; end if;
                r := overlay(r placing d::text from last for 1);
            end if;
            return r;
        end
        $f$;
        create or replace function pg_temp.erp_mask_days(id text, salt text) returns int language sql immutable as $f$
            select (1 + (get_byte(h, 0) * 256 + get_byte(h, 1)) % 180) * case when get_byte(h, 2) % 2 = 0 then 1 else -1 end from sha256(convert_to(salt || 'days:' || id, 'UTF8')) as h
        $f$;
        create or replace function pg_temp.erp_mask_json_text(j jsonb, days int, salt text, fewest int) returns jsonb language plpgsql immutable as $f$
        declare t text := j #>> '{}';
        begin
            return case jsonb_typeof(j)
                when 'object' then coalesce((select jsonb_object_agg(e.key, pg_temp.erp_mask_json_text(e.value, days, salt, fewest)) from jsonb_each(j) as e), '{}'::jsonb)
                when 'array' then coalesce((select jsonb_agg(pg_temp.erp_mask_json_text(a.value, days, salt, fewest) order by a.n) from jsonb_array_elements(j) with ordinality as a(value, n)), '[]'::jsonb)
                when 'number' then case
                    when t ~ '^-?[0-9]+$' and length(ltrim(t, '-')) >= fewest or fewest = 1 then pg_temp.erp_mask_digits(t, salt)::jsonb
                    else j end
                when 'string' then case
                    when t ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' then j
                    when t ~ '^[0-8]\d{3}-\d{2}-\d{2}([T ][0-9:.]+(Z|[+-]\d{2}:?\d{2})?)?$' then to_jsonb(to_char(substr(t, 1, 10)::date + days, 'YYYY-MM-DD') || substr(t, 11))
                    when t ~ '^9999-12-31' and length(t) <= 40 then to_jsonb('9999-12-31'::text)
                    when t ~ '^-?\d+\.\d+$' then case when fewest = 1 then to_jsonb(pg_temp.erp_mask_digits(t, salt)) else j end
                    when t = '' then j
                    else to_jsonb('[masked]'::text) end
                else j end;
        exception when datetime_field_overflow or invalid_datetime_format then
            return to_jsonb('[masked]'::text);
        end
        $f$
        """;

    /// <summary>The fewest digits of a whole number in a json value that get other digits: shorter ones are counts, days and amounts, longer ones can be somebody's number.</summary>
    private const int LongNumber = 7;

    /// <summary>The <see cref="MaskingStrategies.JsonKeys"/> rule: the values under the named keys, at any depth, go as <see cref="JsonTextFunction"/> does it; the rest of the value stays.</summary>
    private const string JsonKeysFunction = """
        create or replace function pg_temp.erp_mask_json_keys(j jsonb, keys text[], days int, salt text, fewest int) returns jsonb language plpgsql immutable as $f$
        begin
            return case jsonb_typeof(j)
                when 'object' then coalesce((select jsonb_object_agg(e.key, case when e.key = any (keys) then pg_temp.erp_mask_json_text(e.value, days, salt, fewest) else pg_temp.erp_mask_json_keys(e.value, keys, days, salt, fewest) end)
                                             from jsonb_each(j) as e), '{}'::jsonb)
                when 'array' then coalesce((select jsonb_agg(pg_temp.erp_mask_json_keys(a.value, keys, days, salt, fewest) order by a.n) from jsonb_array_elements(j) with ordinality as a(value, n)), '[]'::jsonb)
                else j end;
        end
        $f$
        """;

    /// <summary>The strategies done in one statement per column (they need no original): empty, placeholder text, empty json, a fixed value, a random secret.</summary>
    private async Task<long> MaskSetBasedAsync(NpgsqlConnection c, NpgsqlTransaction tx, TableRule table, IReadOnlyDictionary<string, ColumnInfo> present, CancellationToken ct)
    {
        long changed = 0;
        foreach (var rule in table.Columns)
        {
            var column = Sql.Identifier(rule.Column);
            var target = Qualified(table.Table);
            var except = table.Except is { } x ? $" and not coalesce({Sql.Identifier(x)}, false)" : string.Empty;
            if (rule.When is { } when)
            {
                except += $" and {Sql.Identifier(when.Column)} = any(array[{string.Join(", ", when.In.Select(v => $"'{v.Replace("'", "''", StringComparison.Ordinal)}'"))}])"; // values of the shipped profile
            }

            var row = $"pg_temp.erp_mask_days(id::text, '{_salt}'), '{_salt}', {(rule.Column == "custom" ? 1 : LongNumber).ToString(CultureInfo.InvariantCulture)}";
            var (sql, value) = rule.Strategy switch
            {
                MaskingStrategies.Null => ($"update {target} set {column} = null where {column} is not null{except}", (object?)null),
                MaskingStrategies.Text => ($"update {target} set {column} = $1 where {column} is not null and {column} <> ''{except}", MaskingValues.TextPlaceholder),
                MaskingStrategies.Json => ($"update {target} set {column} = case jsonb_typeof({column}) when 'array' then '[]'::jsonb else '{{}}'::jsonb end where {column} is not null{except}", null),
                MaskingStrategies.JsonText => ($"update {target} set {column} = pg_temp.erp_mask_json_text({column}, {row}) where {column} is not null{except}", null),
                MaskingStrategies.JsonKeys => ($"update {target} set {column} = pg_temp.erp_mask_json_keys({column}, string_to_array($1, ','), {row}) where {column} is not null{except}", rule.Value),
                MaskingStrategies.Set => ($"update {target} set {column} = $1::{present[rule.Column].Type} where {column} is distinct from $1::{present[rule.Column].Type}{except}", rule.Value),
                MaskingStrategies.RandomSecret => ($"update {target} set {column} = 'masked:' || replace(gen_random_uuid()::text || gen_random_uuid()::text, '-', '') where {column} is not null{except}", null),
                _ => (null, null),
            };
            if (sql is null)
            {
                continue;
            }

            changed += value is null
                ? await Sql.ExecuteAsync(c, tx, sql, ct).ConfigureAwait(false)
                : await Sql.ExecuteAsync(c, tx, sql, ct, value).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>What stands in a copy in place of a text the customer wrote and nobody shipped.</summary>
    public const string OwnTextLeftOut = "This text was written by the customer and is not kept in a test copy.";

    /// <summary>
    /// Every text of a document or message the customer wrote, an earlier version included, is set back to the shipped text of the same template and language; one nobody shipped gets a fixed sentence
    /// (X3, R-3354). A letter of the copy then prints as a new customer's would, and no name somebody typed into a template reaches a test copy. The rows, their versions and which one is active stay.
    /// </summary>
    private static async Task<long> ShippedTextsAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, CancellationToken ct) => table switch
    {
        "ntf.templates" => await Sql.ExecuteAsync(c, tx, """
            update ntf.templates t
            set subject = case when t.subject is null then null else coalesce(p.subject, $1) end, body = coalesce(p.body, $1)
            from ntf.templates o
            left join lateral (
                select s.subject, s.body from ntf.templates s
                where s.source = 'product' and s.event_code = o.event_code and s.channel = o.channel and s.language = o.language order by s.version desc limit 1) p on true
            where o.id = t.id and t.source <> 'product'
            """, ct, OwnTextLeftOut).ConfigureAwait(false),
        "doc.template_versions" => await Sql.ExecuteAsync(c, tx, """
            update doc.template_versions v
            set body = coalesce(p.body, $1), output_format = coalesce(p.output_format, v.output_format)
            from doc.templates t
            left join lateral (
                select sv.body, sv.output_format from doc.template_versions sv join doc.templates st on st.id = sv.template_id
                where lower(st.code) = lower(t.code) and st.language = t.language and st.company_id is null and (sv.created_by = $2 or (st.source = 'pack' and sv.version = 1))
                order by sv.version desc limit 1) p on true
            where t.id = v.template_id and v.created_by <> $2 and not (t.source = 'pack' and v.version = 1)
            """, ct, OwnTextLeftOut, BaselineSeed.SystemUserId).ConfigureAwait(false),
        _ => throw new InvalidOperationException($"{table}: no shipped texts are known."),
    };

    /// <summary>
    /// Every stored file of the copy gets a small placeholder of its kind instead of its contents (Build item 7: file contents are dropped), encrypted with the
    /// copy's own file key under the copy's own prefix; production's objects are never read, changed or pointed at again.
    /// </summary>
    private static async Task<int> ReplaceFilesAsync(NpgsqlConnection c, NpgsqlTransaction tx, TableRule table, MaskingInputs inputs, CancellationToken ct)
    {
        var rows = new List<(Guid Id, string ContentType, string StorageKey)>();
        await using (var command = Sql.Command(c, tx, $"select id, content_type, storage_key from {Qualified(table.Table)} order by id", []))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        if (rows.Count > 0 && inputs.Files is null)
        {
            throw new MaskingRefusedException([$"{table.Table}: the copy has files but no file store is configured for the masking pass"]);
        }

        var encryptor = new Identity.AesGcmFieldEncryptor(inputs.CopyFileKey, TenantFileKeys.KeyVersion);
        var replaced = 0;
        foreach (var (id, contentType, storageKey) in rows)
        {
            if (storageKey == Contracts.Documents.FileStatuses.PurgedKey)
            {
                continue; // contents already removed
            }

            var placeholder = MaskingPlaceholders.For(contentType);
            var key = $"{TenantFileKeys.Prefix(inputs.CopyCode)}/{id:N}";
            await inputs.Files!.PutAsync(key, encryptor.Encrypt(placeholder, "doc.files:" + id.ToString("D")), ct).ConfigureAwait(false);
            await Sql.ExecuteAsync(c, tx, $"update {Qualified(table.Table)} set storage_key = $2, size_bytes = $3, checksum = $4, key_version = $5 where id = $1", ct,
                id, key, (long)placeholder.Length, FileValidation.Checksum(placeholder), (int)TenantFileKeys.KeyVersion).ConfigureAwait(false);
            replaced++;
        }

        return replaced;
    }

    // ------------------------------------------------------------------ the scan

    /// <summary>
    /// How a person's name is searched for in a column (G31, line A38). A column with a class personal or restricted, or with a masking rule, is searched word by word whatever a list with
    /// a wildcard says; so is every column no list names.
    /// </summary>
    private static NameSearch Search(ColumnInfo column, IReadOnlyList<MaskingProfile> profiles, Dictionary<string, TableRule> rules, HashSet<string> classed)
    {
        if (column.FixedWords || profiles.Any(p => p.Nobody.Businesses.Any(e => NobodyColumns.Names(e, column.Table, column.Column))))
        {
            return NameSearch.None;
        }

        var things = profiles.SelectMany(p => p.Nobody.Things).Where(e => NobodyColumns.Names(e, column.Table, column.Column)).ToList();
        if (things.Count == 0)
        {
            return NameSearch.Words;
        }

        var somebodys = classed.Contains(column.Table + "." + column.Column) || (rules.TryGetValue(column.Table, out var rule) && rule.Columns.Any(c => c.Column == column.Column));
        return somebodys && things.All(e => e.StartsWith('*')) ? NameSearch.Words : NameSearch.Pairs;
    }

    /// <summary>
    /// Searches every text and json column of every table for the sampled originals: each value is split into words, each word of four or more characters is
    /// hashed with SHA-256 in the database and compared with the sample's hashes (the originals are never sent to the database or kept). Where a column holds nobody's
    /// data, a person's name is compared by its neighbouring words or not at all (<see cref="NameSearch"/>).
    /// </summary>
    private async Task<(int Scanned, IReadOnlyList<string> Partly, IReadOnlyList<string> Found)> ScanAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<ColumnInfo> columns, Func<ColumnInfo, NameSearch> search, CancellationToken ct)
    {
        var partly = new List<string>();
        var found = new List<string>();
        if (_sample.Items.Count == 0)
        {
            return (0, partly, found);
        }

        var all = _sample.Items.Select(s => Convert.FromHexString(s.Hash)).ToArray();
        var exact = _sample.Items.Where(s => !s.NameWord).Select(s => Convert.FromHexString(s.Hash)).ToArray();
        var pairs = _pairs.Items.Select(s => Convert.FromHexString(s.Hash)).ToArray();
        var scanned = 0;
        foreach (var table in columns.Where(IsText).GroupBy(x => x.Table, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var rows = await Sql.ScalarAsync<long>(c, tx, $"select count(*) from {Qualified(table.Key)}", ct).ConfigureAwait(false);
            if (rows == 0)
            {
                continue;
            }

            scanned++;
            if (rows > ScanRowLimit)
            {
                partly.Add(table.Key);
            }

            var bySearch = table.ToLookup(search);
            var hit = new HashSet<string>(StringComparer.Ordinal);
            await FindAsync([.. bySearch[NameSearch.Words]], all, neighbours: false).ConfigureAwait(false);
            await FindAsync([.. bySearch[NameSearch.Pairs], .. bySearch[NameSearch.None]], exact, neighbours: false).ConfigureAwait(false);
            await FindAsync([.. bySearch[NameSearch.Pairs]], pairs, neighbours: true).ConfigureAwait(false);
            found.AddRange(table.Where(x => hit.Contains(x.Column)).Select(x => table.Key + "." + x.Column));

            async Task FindAsync(IReadOnlyList<ColumnInfo> list, byte[][] hashes, bool neighbours)
            {
                if (list.Count == 0 || hashes.Length == 0 || await HitsAsync(c, tx, table.Key, list, hashes, neighbours, ct).ConfigureAwait(false) == 0)
                {
                    return;
                }

                // Name the column (table and column only; never the value).
                foreach (var column in list)
                {
                    if (await HitsAsync(c, tx, table.Key, [column], hashes, neighbours, ct).ConfigureAwait(false) > 0)
                    {
                        hit.Add(column.Column);
                    }
                }
            }
        }

        return (scanned, partly, found);
    }

    private const string WordBreak = "[^[:alnum:]@._+-]+";

    /// <summary>Counts the words found; <paramref name="neighbours"/> compares each word with the one after it, as "word word". A stop between two columns keeps their words apart.</summary>
    private static async Task<long> HitsAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, IReadOnlyList<ColumnInfo> columns, byte[][] hashes, bool neighbours, CancellationToken ct)
    {
        var text = string.Join(", ", columns.Select(x => Sql.Identifier(x.Column) + "::text"));
        var source = $"(select concat_ws(' 0 ', {text}) as s from {Qualified(table)} limit {ScanRowLimit.ToString(CultureInfo.InvariantCulture)}) x";
        await using var command = Sql.Command(c, tx, neighbours
            ? $"""
              select count(*) from {source}, lateral (
                  select w.tok, lead(w.tok) over (order by w.n) as following from regexp_split_to_table(lower(x.s), '{WordBreak}') with ordinality w(tok, n) where w.tok <> '') p
              where p.following is not null and sha256(convert_to(p.tok || ' ' || p.following, 'UTF8')) = any($1)
              """
            : $"""
              select count(*) from {source}, regexp_split_to_table(lower(x.s), '{WordBreak}') w(tok)
              where length(w.tok) >= 4 and sha256(convert_to(w.tok, 'UTF8')) = any($1)
              """, [hashes]);
        command.Parameters[0].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea;
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static bool IsText(ColumnInfo column) =>
        column.Type is "text" or "jsonb" or "json" or "text[]" || column.Type.StartsWith("character", StringComparison.Ordinal);

    /// <summary>Adds the original to the scan's sample when it can be told apart from ordinary words, and returns the fake.</summary>
    private string Sampled(string original, string fake)
    {
        AddSample(original, fake);
        return fake;
    }

    /// <summary>A name: each of its words is a sample on its own (a name is found wherever one of its words was written).</summary>
    private string SampledWords(string original, string fake)
    {
        var fakes = fake.Split(' ');
        var words = original.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            AddSample(words[i], i < fakes.Length ? fakes[i] : fake);
        }

        return fake;
    }

    private void AddSample(string original, string fake)
    {
        var word = original.Trim().ToLowerInvariant();
        if (word.Length < 4 || string.Equals(word, fake.Trim(), StringComparison.OrdinalIgnoreCase) || IsFake(word) || !Whole(word))
        {
            return; // a word the scan's split would not keep whole, or one a fake could legitimately be
        }

        // A value of letters only can be a word of a name whatever column it came from (a user name "habib"); a number, an address or a code cannot.
        _sample.Add(word, nameWord: !word.Any(ch => char.IsDigit(ch) || ch == '@'));
    }

    private static bool IsFake(string word) => MaskingValues.Names.Any(n => string.Equals(n, word, StringComparison.OrdinalIgnoreCase)) || MaskingValues.LocalNames.Contains(word, StringComparer.Ordinal);

    /// <summary>The scan's split keeps the word in one piece.</summary>
    private static bool Whole(string word) => word.All(ch => char.IsLetterOrDigit(ch) || ch is '@' or '.' or '_' or '+' or '-');

    /// <summary>The columns that are one name in several parts, in the order it is written.</summary>
    private static readonly string[] NameParts = ["first_name", "middle_name", "last_name"];

    /// <summary>The neighbouring words of the row's names (G31, line A38): a name in parts as one, first and last word also without the middle; every other name by itself.</summary>
    private void SampleNames(IReadOnlyList<ColumnRule> rowRules, IReadOnlyDictionary<string, object?> row)
    {
        var names = rowRules.Where(r => r.Pairs && r.Strategy is (MaskingStrategies.Name or MaskingStrategies.LocalName)).ToList();
        string[] Words(string column) => (row.GetValueOrDefault(column)?.ToString() ?? string.Empty).ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var words in names.Where(r => !NameParts.Contains(r.Column, StringComparer.Ordinal)).Select(r => Words(r.Column))
            .Append([.. NameParts.Where(p => names.Any(n => n.Column == p)).SelectMany(Words)]))
        {
            for (var i = 0; i + 1 < words.Length; i++)
            {
                AddPair(words[i], words[i + 1]);
            }

            if (words.Length > 2)
            {
                AddPair(words[0], words[^1]);
            }
        }
    }

    private void AddPair(string first, string second)
    {
        // An initial or a two-letter word says as little as a single word does; two words a fake could be are no finding.
        if (first.Length >= 3 && second.Length >= 3 && Whole(first) && Whole(second) && !(IsFake(first) && IsFake(second)))
        {
            _pairs.Add(first + " " + second, nameWord: true);
        }
    }

    /// <summary>A uniform sample over the whole pass, as hashes only, so the last tables are as likely to be checked as the first.</summary>
    private sealed class Reservoir
    {
        private readonly List<(string Hash, bool NameWord)> _items = [];
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private long _seen;

        public List<(string Hash, bool NameWord)> Items => _items;

        public void Add(string value, bool nameWord)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
            if (_held.Contains(hash))
            {
                return;
            }

            _seen++;
            if (_items.Count < SampleSize)
            {
                _items.Add((hash, nameWord));
                _held.Add(hash);
                return;
            }

            var slot = RandomNumberGenerator.GetInt32((int)Math.Min(_seen, int.MaxValue));
            if (slot < SampleSize)
            {
                _held.Remove(_items[slot].Hash);
                _items[slot] = (hash, nameWord);
                _held.Add(hash);
            }
        }
    }

    // ------------------------------------------------------------------ catalogue reads

    private static async Task<IReadOnlyList<ColumnInfo>> ColumnsAsync(NpgsqlConnection c, CancellationToken ct)
    {
        var list = new List<ColumnInfo>();
        await using var command = Sql.Command(c, null, """
            select n.nspname || '.' || cl.relname, a.attname, format_type(a.atttypid, a.atttypmod), not a.attnotnull, a.attgenerated <> '',
                   exists (select 1 from pg_constraint k where k.conrelid = cl.oid and k.contype = 'c' and k.convalidated and k.conkey = array[a.attnum]
                           and pg_get_constraintdef(k.oid) ~ '^CHECK \(\([a-z0-9_"]+ = (ANY \(ARRAY\[(''[^'']*''::text(, )?)+\]\)|''[^'']*''::text)\)\)$')
            from pg_class cl join pg_namespace n on n.oid = cl.relnamespace
            join pg_attribute a on a.attrelid = cl.oid and a.attnum > 0 and not a.attisdropped
            where cl.relkind in ('r', 'p') and not cl.relispartition and n.nspname not like 'pg\_%' and n.nspname <> 'information_schema'
            order by 1, a.attnum
            """, []);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ColumnInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5)));
        }

        return list;
    }

    private static async Task<IReadOnlyList<ForeignKey>> ForeignKeysAsync(NpgsqlConnection c, CancellationToken ct)
    {
        var rows = new List<(string Name, string Table, string Column, bool Nullable, string Target)>();
        await using (var command = Sql.Command(c, null, """
            select k.conname || '@' || sn.nspname, sn.nspname || '.' || sc.relname, a.attname, not a.attnotnull, tn.nspname || '.' || tc.relname
            from pg_constraint k
            join pg_class sc on sc.oid = k.conrelid join pg_namespace sn on sn.oid = sc.relnamespace
            join pg_class tc on tc.oid = k.confrelid join pg_namespace tn on tn.oid = tc.relnamespace
            join pg_attribute a on a.attrelid = k.conrelid and a.attnum = any(k.conkey)
            where k.contype = 'f' and k.conparentid = 0 and not sc.relispartition and sn.nspname not like 'pg\_%' and sn.nspname <> 'information_schema'
            order by 1, 3
            """, []))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetString(4)));
            }
        }

        return [.. rows.GroupBy(r => r.Name, StringComparer.Ordinal).Select(g => new ForeignKey(g.First().Table, [.. g.Select(r => (r.Column, r.Nullable))], g.First().Target))];
    }

    private static IEnumerable<string> TemplateColumns(string template)
    {
        var i = 0;
        while ((i = template.IndexOf('{', i)) >= 0)
        {
            var close = template.IndexOf('}', i);
            var token = template[(i + 1)..close];
            var name = token.Split(':')[0];
            if (!name.StartsWith("value", StringComparison.Ordinal))
            {
                yield return name;
            }

            i = close + 1;
        }
    }

    private static string Qualified(string table)
    {
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        return Sql.Identifier(table[..dot]) + "." + Sql.Identifier(table[(dot + 1)..]);
    }

    private static string Hex(byte[] bytes) => "\\x" + Convert.ToHexStringLower(bytes);

    /// <summary>A value as the text the update casts back to the column's type (unchanged values are written back as they were).</summary>
    private static string? Text(object? value, string type) => value switch
    {
        null => null,
        byte[] bytes => Hex(bytes),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt when type == "date" => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("o", CultureInfo.InvariantCulture),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}

/// <summary>Tiny contents that stand in for a masked copy's files, one per kind (a viewer still opens them).</summary>
public static class MaskingPlaceholders
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes(
        "%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n" +
        "3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 100]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n");

    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=");

    private static readonly byte[] Plain = Encoding.UTF8.GetBytes("This file was replaced when the copy was masked.\n");

    public static byte[] For(string contentType) => (contentType ?? string.Empty).ToLowerInvariant() switch
    {
        "application/pdf" => Pdf,
        "image/png" => Png,
        "image/jpeg" or "image/jpg" => Jpeg,
        _ => Plain,
    };
}
