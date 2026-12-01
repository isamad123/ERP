using System.Globalization;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Application.Itg;

/// <summary>A mapping row of the customer: the two account codes (the customer's chart is only text) a fact of this kind and key posts to; a null allocation means any.</summary>
public sealed record JournalMapping(string Kind, string Key, string? Allocation, string DebitAccount, string CreditAccount);

/// <summary>One accounting event as the journal builder reads it.</summary>
public sealed record JournalEventInput(Guid EventId, string Reference, DateOnly Date, string Currency, string? ReversesReference, IReadOnlyList<JournalFact> Facts);

/// <summary>A line of the journal: exactly one of debit and credit is not zero.</summary>
public sealed record JournalLine(int LineNo, string Reference, DateOnly Date, string Account, decimal Debit, decimal Credit, string Currency, string? Allocation, string? Project, string Memo, string? Reverses);

/// <summary>A fact no mapping covers (the journal is incomplete and its export is refused until the customer maps it).</summary>
public sealed record JournalUnmapped(string Kind, string Key, string? Allocation);

/// <summary>The result of building a journal. <see cref="Complete"/>: nothing is unmapped. <see cref="Balanced"/>: debits equal credits in every currency.</summary>
public sealed record JournalBuild(IReadOnlyList<JournalLine> Lines, IReadOnlyList<JournalUnmapped> Unmapped, decimal TotalDebit, decimal TotalCredit, bool Balanced)
{
    public bool Complete => Unmapped.Count == 0;
}

/// <summary>A column of a file format: the heading and the journal field it shows (<see cref="JournalFiles.Fields"/>).</summary>
public sealed record JournalColumn(string Header, string Field);

/// <summary>A journal file layout, held as data (an item of the option list <c>itg.journal_formats</c>): kind <c>csv</c> or <c>json</c>, delimiter, date format and columns.</summary>
public sealed record JournalFormat(string Code, string Kind, char Delimiter, string DateFormat, IReadOnlyList<JournalColumn> Columns);

/// <summary>
/// The journal rules, pure (slice S1.45, Q1 to Q3): a fact becomes a debit on the mapping's debit account and a credit on its credit account (a negative fact the other
/// way round), so every journal balances by construction and the check proves it. The most specific mapping wins (the fact's own allocation, else the mapping for any
/// allocation); a fact without a mapping is listed, never guessed. Employee detail is never in an event, so never in a journal (Q3). Output order is the events'
/// order, then the facts' order, debit before credit, so the same input is always the same file.
/// </summary>
public static class JournalRules
{
    public const int Scale = 4;

    public static JournalBuild Build(IReadOnlyList<JournalEventInput> events, IReadOnlyList<JournalMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(mappings);
        var exact = new Dictionary<(string, string, string), JournalMapping>();
        var any = new Dictionary<(string, string), JournalMapping>();
        foreach (var m in mappings)
        {
            if (m.Allocation is null)
            {
                any.TryAdd((m.Kind, m.Key), m);
            }
            else
            {
                exact.TryAdd((m.Kind, m.Key, m.Allocation), m);
            }
        }

        var lines = new List<JournalLine>();
        var unmapped = new List<JournalUnmapped>();
        var seen = new HashSet<(string, string, string?)>();
        var no = 0;
        foreach (var e in events)
        {
            foreach (var f in e.Facts)
            {
                var amount = decimal.Round(f.Amount, Scale, MidpointRounding.ToEven);
                if (amount == 0m)
                {
                    continue;
                }

                var m = f.Allocation is not null && exact.TryGetValue((f.Kind, f.Key, f.Allocation), out var x) ? x : any.GetValueOrDefault((f.Kind, f.Key));
                if (m is null)
                {
                    if (seen.Add((f.Kind, f.Key, f.Allocation)))
                    {
                        unmapped.Add(new JournalUnmapped(f.Kind, f.Key, f.Allocation));
                    }

                    continue;
                }

                var abs = Math.Abs(amount);
                var debitAccount = amount > 0m ? m.DebitAccount : m.CreditAccount;
                var creditAccount = amount > 0m ? m.CreditAccount : m.DebitAccount;
                var memo = f.Memo ?? $"{f.Kind}:{f.Key}";
                lines.Add(new JournalLine(++no, e.Reference, e.Date, debitAccount, abs, 0m, e.Currency, f.Allocation, f.Project, memo, e.ReversesReference));
                lines.Add(new JournalLine(++no, e.Reference, e.Date, creditAccount, 0m, abs, e.Currency, f.Allocation, f.Project, memo, e.ReversesReference));
            }
        }

        var debit = lines.Sum(l => l.Debit);
        var credit = lines.Sum(l => l.Credit);
        var balanced = lines.GroupBy(l => l.Currency, StringComparer.Ordinal).All(g => g.Sum(l => l.Debit) == g.Sum(l => l.Credit));
        return new JournalBuild(lines, unmapped.OrderBy(u => u.Kind, StringComparer.Ordinal).ThenBy(u => u.Key, StringComparer.Ordinal).ThenBy(u => u.Allocation ?? string.Empty, StringComparer.Ordinal).ToList(), debit, credit, balanced);
    }

    /// <summary>The totals of an event's facts for the stub's check: debits and credits both come to the sum of the absolute amounts.</summary>
    public static decimal EventTotal(IEnumerable<JournalFact> facts) => facts.Sum(f => Math.Abs(decimal.Round(f.Amount, Scale, MidpointRounding.ToEven)));

    /// <summary>The facts negated (a reversal of an event).</summary>
    public static IReadOnlyList<JournalFact> Negate(IEnumerable<JournalFact> facts) => [.. facts.Select(f => f with { Amount = -f.Amount })];
}

/// <summary>Writes journal files from a format (csv or json) and reads a format from option-list attributes. Pure.</summary>
public static class JournalFiles
{
    public static IReadOnlyList<string> Fields { get; } =
        ["journal_no", "line_no", "date", "account", "debit", "credit", "currency", "allocation", "project", "memo", "reverses"];

    public const string Csv = "csv";
    public const string Json = "json";

    /// <summary>Reads the layout from an option item's attributes (<c>kind</c>, <c>delimiter</c>, <c>dateFormat</c>, <c>columns</c> as [{header, field}]); null with the reason when it is unusable.</summary>
    public static JournalFormat? ParseFormat(string code, JsonElement attributes, out string? error)
    {
        error = null;
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            error = "errors.journal.format_invalid";
            return null;
        }

        var kind = attributes.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        if (kind is not (Csv or Json))
        {
            error = "errors.journal.format_invalid";
            return null;
        }

        var delimiter = attributes.TryGetProperty("delimiter", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { Length: 1 } ds ? ds[0] : ',';
        var dateFormat = attributes.TryGetProperty("dateFormat", out var df) && df.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(df.GetString()) ? df.GetString()! : "yyyy-MM-dd";
        var columns = new List<JournalColumn>();
        if (attributes.TryGetProperty("columns", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                var header = c.ValueKind == JsonValueKind.Object && c.TryGetProperty("header", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                var field = c.ValueKind == JsonValueKind.Object && c.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                if (header is null || field is null || !Fields.Contains(field, StringComparer.Ordinal))
                {
                    error = "errors.journal.format_invalid";
                    return null;
                }

                columns.Add(new JournalColumn(header, field));
            }
        }

        if (columns.Count == 0 || delimiter is '"' or '\r' or '\n')
        {
            error = "errors.journal.format_invalid";
            return null;
        }

        try
        {
            _ = new DateOnly(2000, 1, 2).ToString(dateFormat, CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            error = "errors.journal.format_invalid";
            return null;
        }

        return new JournalFormat(code, kind, delimiter, dateFormat, columns);
    }

    public static string FileName(JournalFormat format, string stem) => $"{stem}.{(format.Kind == Json ? "json" : "csv")}";

    public static string ContentType(JournalFormat format) => format.Kind == Json ? "application/json; charset=utf-8" : "text/csv; charset=utf-8";

    public static byte[] Write(JournalFormat format, IReadOnlyList<JournalLine> lines)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(lines);
        var utf8 = new UTF8Encoding(false);
        if (format.Kind == Json)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartArray();
                foreach (var line in lines)
                {
                    w.WriteStartObject();
                    foreach (var c in format.Columns)
                    {
                        w.WriteString(c.Header, Value(format, line, c.Field));
                    }

                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            return stream.ToArray();
        }

        var sb = new StringBuilder();
        sb.Append(string.Join(format.Delimiter, format.Columns.Select(c => Quote(format, Safe(c.Header))))).Append("\r\n");
        foreach (var line in lines)
        {
            sb.Append(string.Join(format.Delimiter, format.Columns.Select(c => Quote(format, Safe(Value(format, line, c.Field)))))).Append("\r\n");
        }

        return utf8.GetBytes(sb.ToString());
    }

    private static string Value(JournalFormat format, JournalLine l, string field) => field switch
    {
        "journal_no" => l.Reference,
        "line_no" => l.LineNo.ToString(CultureInfo.InvariantCulture),
        "date" => l.Date.ToString(format.DateFormat, CultureInfo.InvariantCulture),
        "account" => l.Account,
        "debit" => l.Debit.ToString("0.0000", CultureInfo.InvariantCulture),
        "credit" => l.Credit.ToString("0.0000", CultureInfo.InvariantCulture),
        "currency" => l.Currency,
        "allocation" => l.Allocation ?? string.Empty,
        "project" => l.Project ?? string.Empty,
        "memo" => l.Memo,
        "reverses" => l.Reverses ?? string.Empty,
        _ => string.Empty,
    };

    /// <summary>Text a spreadsheet would run as a formula gets a leading apostrophe (as the export centre does); amounts are never negative so they are not affected.</summary>
    private static string Safe(string text) => text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + text : text;

    private static string Quote(JournalFormat format, string text) =>
        text.IndexOfAny([format.Delimiter, '"', '\r', '\n']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
}
