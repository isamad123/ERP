using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Erp.Kernel.Application.ControlPlane.Masking;

/// <summary>What the masking pass does with one column (slice S1.63b, Build item 7). The closed list of strategies is <see cref="MaskingStrategies"/>.</summary>
public sealed record ColumnRule(
    string Column,
    string Strategy,
    string? Reason = null,
    bool Encrypted = false,
    string? Purpose = null,
    string? Last4 = null,
    IndexRule? Index = null,
    string? Value = null,
    bool Pairs = true,
    RowCondition? When = null);

/// <summary>
/// Limits a rule to the rows whose <paramref name="Column"/> holds one of <paramref name="In"/> (review G31 M1): a table of mixed values, such as the settings, keeps the codes the product reads,
/// and only the texts people write are masked.
/// </summary>
public sealed record RowCondition(string Column, IReadOnlyList<string> In);

/// <summary>A keyed lookup hash (blind index) worked out again from the fake value with the copy's own key: column, purpose and input template.</summary>
public sealed record IndexRule(string Column, string Purpose, string Input);

/// <summary>
/// What the masking pass does with one table: <c>mask</c> its columns (the default) or <c>clear</c> every row (secrets, logs, the audit). <see cref="Except"/> names a
/// boolean column whose true rows are not people and stay as they are (the system user). <see cref="Scan"/> false leaves a catalogue of the product's own
/// texts (setting names, role names, templates) out of the scan for production values, with the reason: such texts hold ordinary words a name can share.
/// <see cref="Shipped"/> true sets every text the customer wrote back to the one the product or a pack shipped (X3, R-3354): what people write into a template can name somebody.
/// </summary>
public sealed record TableRule(string Table, string Action, string? Reason, IReadOnlyList<ColumnRule> Columns, bool Files, string? Except = null, bool Scan = true, bool Shipped = false)
{
    /// <summary>The tables whose shipped texts the engine knows.</summary>
    public static IReadOnlyList<string> WithShippedTexts { get; } = ["doc.template_versions", "ntf.templates"];

    public bool Clears => Action == MaskingStrategies.Clear;
}

/// <summary>
/// The columns that hold nobody's data (G31, line A38): names of things, whose words a person's name can share ("Habib Bank", "Iqbal Day"). The search for real values after the masking judges
/// a person's name there by more than one word. In a column of <see cref="Things"/> two neighbouring words of a name are still a finding; in a column of
/// <see cref="Businesses"/> (companies, banks, schools, places, streets: often called after people) names are not compared at all. E-mail addresses, phone numbers and numbers of people are
/// searched for in all of them. An entry is <c>table.column</c>, or <c>*.column</c> for every table, where the column may begin with <c>*</c> (<c>*.*_code</c>). A list is a reviewed decision:
/// a column nobody has listed is searched word by word, as ever. The question for each: can somebody be named in it? A text people write in their own words (a description, a note, a reason, an
/// instruction, the body of an article) always can, so it gets a masking rule; one that is listed all the same (the product's own help texts) has a reason of its own in <see cref="Reasons"/>
/// (review G31 M1).
/// </summary>
public sealed record NobodyColumns(string Reason, IReadOnlyList<string> Things, IReadOnlyList<string> Businesses)
{
    public static readonly NobodyColumns None = new(string.Empty, [], []);

    /// <summary>Why a listed column whose name says that people write in it holds nobody's data, one by one.</summary>
    public IReadOnlyDictionary<string, string> Reasons { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>What the last word of a column's name says when people write in it in their own words.</summary>
    private static readonly string[] WrittenWords =
        ["note", "notes", "reason", "reasons", "comment", "comments", "description", "details", "feedback", "body", "text", "instructions", "deliverables", "purpose", "message", "welcome", "help",
            "responsibilities", "qualifications", "justification"];

    /// <summary>True when the column's name says that people write in it in their own words (<c>change_reason</c>, <c>body_i18n</c>).</summary>
    public static bool Written(string column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var name = column.EndsWith("_i18n", StringComparison.Ordinal) ? column[..^5] : column;
        return WrittenWords.Any(w => name == w || name.EndsWith("_" + w, StringComparison.Ordinal));
    }

    /// <summary>True when <paramref name="entry"/> names the column.</summary>
    public static bool Names(string entry, string table, string column)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dot = entry.LastIndexOf('.');
        var (where, what) = (entry[..dot], entry[(dot + 1)..]);
        return (where == "*" || where == table) && (what.StartsWith('*') ? column.EndsWith(what[1..], StringComparison.Ordinal) : what == column);
    }

    /// <summary>What is wrong with the lists themselves.</summary>
    public IEnumerable<string> Problems()
    {
        if (Things.Count + Businesses.Count > 0 && string.IsNullOrWhiteSpace(Reason))
        {
            yield return "nobody: columns that hold nobody's data say why";
        }

        foreach (var entry in Things.Concat(Businesses).Where(e => !System.Text.RegularExpressions.Regex.IsMatch(e, @"^([a-z][a-z0-9_]*\.[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*|\*\.\*?[a-z_][a-z0-9_]*)$")))
        {
            yield return $"nobody: {entry} is not schema.table.column or *.column";
        }

        foreach (var entry in Things.Intersect(Businesses, StringComparer.Ordinal))
        {
            yield return $"nobody: {entry} is in both lists";
        }

        foreach (var entry in Businesses.Where(e => e.StartsWith('*')))
        {
            yield return $"nobody: {entry}: a column whose names are not compared at all is named one by one";
        }

        foreach (var entry in Things.Concat(Businesses).Where(e => Written(e[(e.LastIndexOf('.') + 1)..].TrimStart('*')) && (e.StartsWith('*') || string.IsNullOrWhiteSpace(Reasons.GetValueOrDefault(e)))))
        {
            yield return $"nobody: {entry}: people write in it in their own words, so it gets a masking rule, or is named one by one with a reason of its own";
        }

        foreach (var entry in Reasons.Keys.Where(k => !Things.Contains(k, StringComparer.Ordinal) && !Businesses.Contains(k, StringComparer.Ordinal)))
        {
            yield return $"nobody: a reason for {entry}, which is not listed";
        }
    }
}

/// <summary>One module's shipped masking profile (<c>Access/masking-profile.json</c>), recorded in cp.masking_profiles by version.</summary>
public sealed record MaskingProfile(string Module, int Version, IReadOnlyList<TableRule> Tables, string Checksum)
{
    /// <summary>The reviewed columns that hold nobody's data (<c>nobody</c> of the file).</summary>
    public NobodyColumns Nobody { get; init; } = NobodyColumns.None;

    /// <summary>Reads and checks a profile file; a profile with an unknown strategy, a missing reason or a broken index template is refused.</summary>
    public static MaskingProfile Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var module = root.GetProperty("module").GetString() ?? throw new FormatException("A masking profile names its module.");
        var version = root.GetProperty("version").GetInt32();
        var tables = new List<TableRule>();
        foreach (var table in root.GetProperty("tables").EnumerateObject())
        {
            var action = table.Value.TryGetProperty("action", out var a) ? a.GetString() ?? MaskingStrategies.Mask : MaskingStrategies.Mask;
            var reason = table.Value.TryGetProperty("reason", out var r) ? r.GetString() : null;
            var files = table.Value.TryGetProperty("files", out var f) && f.GetBoolean();
            var except = table.Value.TryGetProperty("except", out var x) ? x.GetString() : null;
            var scan = !table.Value.TryGetProperty("scan", out var sc) || sc.GetBoolean();
            var shipped = table.Value.TryGetProperty("shipped", out var sh) && sh.GetBoolean();
            var columns = new List<ColumnRule>();
            if (table.Value.TryGetProperty("columns", out var cols))
            {
                foreach (var column in cols.EnumerateObject())
                {
                    var c = column.Value;
                    IndexRule? index = null;
                    if (c.TryGetProperty("index", out var ix))
                    {
                        index = new IndexRule(ix.GetProperty("column").GetString()!, ix.GetProperty("purpose").GetString()!, ix.GetProperty("input").GetString()!);
                    }

                    columns.Add(new ColumnRule(
                        column.Name,
                        c.GetProperty("strategy").GetString()!,
                        c.TryGetProperty("reason", out var cr) ? cr.GetString() : null,
                        c.TryGetProperty("encrypted", out var e) && e.GetBoolean(),
                        c.TryGetProperty("purpose", out var p) ? p.GetString() : null,
                        c.TryGetProperty("last4", out var l) ? l.GetString() : null,
                        index,
                        c.TryGetProperty("value", out var v) ? v.GetString() : null,
                        !c.TryGetProperty("pairs", out var ps) || ps.GetBoolean(),
                        c.TryGetProperty("when", out var w) ? new RowCondition(w.GetProperty("column").GetString()!, [.. w.GetProperty("in").EnumerateArray().Select(i => i.GetString()!)]) : null));
                }
            }

            tables.Add(new TableRule(table.Name, action, reason, columns, files, except, scan, shipped));
        }

        var nobody = NobodyColumns.None;
        if (root.TryGetProperty("nobody", out var n))
        {
            static IReadOnlyList<string> List(JsonElement of, string name) => of.TryGetProperty(name, out var list) ? [.. list.EnumerateArray().Select(e => e.GetString() ?? string.Empty)] : [];
            nobody = new NobodyColumns(n.TryGetProperty("reason", out var why) ? why.GetString() ?? string.Empty : string.Empty, List(n, "things"), List(n, "businesses"))
            {
                Reasons = n.TryGetProperty("reasons", out var each) ? each.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString() ?? string.Empty, StringComparer.Ordinal) : [],
            };
        }

        var profile = new MaskingProfile(module, version, tables, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))) { Nobody = nobody };
        var problems = profile.Problems();
        return problems.Count == 0 ? profile : throw new FormatException($"Masking profile {module} v{version}: " + string.Join("; ", problems));
    }

    /// <summary>Everything wrong with the profile itself (before any database is looked at).</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>(Nobody.Problems());
        foreach (var table in Tables)
        {
            if (table.Action is not (MaskingStrategies.Mask or MaskingStrategies.Clear))
            {
                problems.Add($"{table.Table}: action {table.Action} is not mask or clear");
            }

            if ((table.Clears || !table.Scan) && string.IsNullOrWhiteSpace(table.Reason))
            {
                problems.Add($"{table.Table}: a cleared table, or one left out of the scan, says why");
            }

            if (table.Shipped && !TableRule.WithShippedTexts.Contains(table.Table))
            {
                problems.Add($"{table.Table}: the product ships no texts for this table");
            }

            var derived = table.Columns.Where(c => c.Strategy == MaskingStrategies.Derived).Select(c => c.Column).ToHashSet(StringComparer.Ordinal);
            var targets = table.Columns.SelectMany(c => new[] { c.Last4, c.Index?.Column }).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var column in table.Columns)
            {
                var where = $"{table.Table}.{column.Column}";
                if (!MaskingStrategies.All.Contains(column.Strategy))
                {
                    problems.Add($"{where}: unknown strategy {column.Strategy}");
                }

                if (column.Strategy == MaskingStrategies.Keep && string.IsNullOrWhiteSpace(column.Reason))
                {
                    problems.Add($"{where}: a kept column says why");
                }

                if (!column.Pairs && (column.Strategy is not (MaskingStrategies.Name or MaskingStrategies.LocalName) || string.IsNullOrWhiteSpace(column.Reason)))
                {
                    problems.Add($"{where}: pairs is for a name only, and says why it is off");
                }

                if (column.When is { } when && (when.In.Count == 0 || column.Strategy is not (MaskingStrategies.Text or MaskingStrategies.JsonText or MaskingStrategies.JsonKeys or MaskingStrategies.Json or MaskingStrategies.Null)))
                {
                    problems.Add($"{where}: when names at least one value and goes with a text, json or null rule only");
                }

                if (column.Strategy == MaskingStrategies.Set && column.Value is null)
                {
                    problems.Add($"{where}: set needs a value");
                }

                if (column.Strategy == MaskingStrategies.JsonKeys && string.IsNullOrWhiteSpace(column.Value))
                {
                    problems.Add($"{where}: json_keys names its keys");
                }

                if (column.Encrypted != MaskingStrategies.EncryptedOnes.Contains(column.Strategy) && column.Strategy is not (MaskingStrategies.Null or MaskingStrategies.Derived))
                {
                    problems.Add($"{where}: strategy {column.Strategy} {(column.Encrypted ? "cannot read" : "needs")} an encrypted value");
                }

                if (column.Encrypted && column.Strategy != MaskingStrategies.Null && string.IsNullOrWhiteSpace(column.Purpose))
                {
                    problems.Add($"{where}: an encrypted value names its purpose");
                }

                if (column.Index is { } index)
                {
                    try
                    {
                        _ = MaskingValues.Fill(index.Input, "X", new TokenProbe());
                    }
                    catch (FormatException ex)
                    {
                        problems.Add($"{where}: {ex.Message}");
                    }
                }
            }

            foreach (var column in derived.Where(d => !targets.Contains(d)))
            {
                problems.Add($"{table.Table}.{column}: derived, but no rule of the table works it out");
            }

            foreach (var column in targets.Where(t => !derived.Contains(t)))
            {
                problems.Add($"{table.Table}.{column}: worked out by another rule, so it is listed as derived");
            }
        }

        return problems;
    }

    /// <summary>Accepts any column name (template syntax check only).</summary>
    private sealed class TokenProbe : Dictionary<string, object?>, IReadOnlyDictionary<string, object?>
    {
        bool IReadOnlyDictionary<string, object?>.TryGetValue(string key, out object? value)
        {
            value = null;
            return true;
        }
    }
}

/// <summary>The closed list of masking strategies (slice S1.63b, Build item 7).</summary>
public static class MaskingStrategies
{
    public const string Mask = "mask";
    public const string Clear = "clear";

    /// <summary>Kept as it is; the rule says why (a code, an amount, a structure that identifies nobody once names are masked).</summary>
    public const string Keep = "keep";

    /// <summary>Emptied (the column must allow empty).</summary>
    public const string Null = "null";

    /// <summary>A person's name, word by word.</summary>
    public const string Name = "name";

    /// <summary>A name in the local script.</summary>
    public const string LocalName = "local_name";

    public const string Email = "email";
    public const string Username = "username";
    public const string Phone = "phone";

    /// <summary>A contact value of any kind: an address is masked as <see cref="Email"/>, anything else as <see cref="Phone"/>.</summary>
    public const string Contact = "contact";

    /// <summary>Format-preserving: digits for digits, letters for letters (identifiers, account and registration numbers).</summary>
    public const string Shape = "shape";
    public const string Iban = "iban";

    /// <summary>Free text replaced by a placeholder.</summary>
    public const string Text = "text";

    /// <summary>A json value replaced by an empty object or array.</summary>
    public const string Json = "json";

    /// <summary>
    /// A json value whose structure stays and whose text leaves are replaced by a placeholder (review H1, R-759): ids, decimal amounts, short numbers and yes-or-no values stay, ISO dates
    /// move like the date columns and long whole numbers get other digits (G31; in custom fields every number), so approval routes and custom fields keep their shape; names, addresses,
    /// numbers written as text and free text go.
    /// </summary>
    public const string JsonText = "json_text";

    /// <summary>
    /// A json value of which only the text under the named keys (<see cref="ColumnRule.Value"/>, separated by commas) is masked, as <see cref="JsonText"/> does it, and everything else stays: for a
    /// log whose codes the product reads (a payroll run's stages) and whose reasons and comments people write (S1.82a, R-2176).
    /// </summary>
    public const string JsonKeys = "json_keys";

    public const string DateShift = "date_shift";
    public const string FileName = "file_name";

    /// <summary>A fixed value (an API client set to revoked).</summary>
    public const string Set = "set";

    /// <summary>A random secret nobody knows (a non-empty secret hash).</summary>
    public const string RandomSecret = "random_secret";

    /// <summary>Encrypted with production's key: decrypted, masked as <see cref="Shape"/>, encrypted with the copy's key.</summary>
    public const string EncryptedShape = "encrypted_shape";

    /// <summary>Encrypted with production's key: decrypted, masked as <see cref="Iban"/>, encrypted with the copy's key.</summary>
    public const string EncryptedIban = "encrypted_iban";

    /// <summary>Encrypted with production's key and not personal (a company's own account): the same value encrypted again with the copy's key.</summary>
    public const string Rekey = "rekey";

    /// <summary>Worked out by another rule of the table (a last-four column or a lookup hash).</summary>
    public const string Derived = "derived";

    public static readonly IReadOnlySet<string> EncryptedOnes = new HashSet<string>(StringComparer.Ordinal) { EncryptedShape, EncryptedIban, Rekey };

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Keep, Null, Name, LocalName, Email, Username, Phone, Contact, Shape, Iban, Text, Json, JsonText, JsonKeys, DateShift, FileName, Set, RandomSecret, EncryptedShape, EncryptedIban, Rekey, Derived,
    };
}
