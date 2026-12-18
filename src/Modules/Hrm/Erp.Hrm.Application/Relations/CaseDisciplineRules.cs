using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Erp.Hrm.Application.Relations;

/// <summary>
/// The document templates of a case type by stage (slice S1.72b Build item 8; FR-HRM-ERL-02): <c>{stageCode: [templateCode, ...]}</c>. A template is an S1.24b
/// document template of entity <c>hrm.case_notes</c> (the notice, hearing record, decision or appeal it is made from); its existence is checked when a document is
/// made, so a type may name a template the customer adds later. At most ten per stage; codes are lower-case.
/// </summary>
public static partial class CaseTemplates
{
    public const string Invalid = "errors.hrm.case_type.templates_invalid";
    public const int MaxPerStage = 10;

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    /// <summary>The templates by stage, or null when the value is malformed or names a stage the type does not have.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? Read(JsonElement json, IReadOnlyList<CaseStage> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (json.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return map;
        }

        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var p in json.EnumerateObject())
        {
            if (stages.All(s => s.Code != p.Name) || p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() > MaxPerStage)
            {
                return null;
            }

            var codes = new List<string>();
            foreach (var c in p.Value.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.String || c.GetString() is not { } code || !CodePattern().IsMatch(code) || codes.Contains(code))
                {
                    return null;
                }

                codes.Add(code);
            }

            map[p.Name] = codes;
        }

        return map;
    }

    /// <summary>Every template a type names, whatever the stage (a document may be made of an earlier stage's note).</summary>
    public static bool Names(IReadOnlyDictionary<string, IReadOnlyList<string>> templates, string code)
    {
        ArgumentNullException.ThrowIfNull(templates);
        return templates.Values.Any(v => v.Contains(code, StringComparer.Ordinal));
    }
}

/// <summary>The checks of a case type that S1.72b adds (finding 5, Build item 9; R-1290, R-1291).</summary>
public static class CaseTypeChecks
{
    public const string HarassmentSensitive = "errors.hrm.case_type.harassment_sensitive";
    public const string AnonymousKind = "errors.hrm.case_type.anonymous_kind";

    /// <summary>A harassment type is always sensitive (ERL-03: dedicated routing, committee, restricted notices).</summary>
    public static string? Level(string? kind, string? confidentiality) =>
        kind == CaseKinds.Harassment && confidentiality is not null && confidentiality != CaseLevels.Sensitive ? HarassmentSensitive : null;

    /// <summary>Only a complaint, harassment, an incident or another matter may be reported anonymously.</summary>
    public static string? Anonymous(string? kind, bool anonymousAllowed) =>
        anonymousAllowed && (kind is null || !CaseKinds.Anonymous.Contains(kind)) ? AnonymousKind : null;
}

/// <summary>
/// The follow-up code of an anonymous report (slice S1.72b Build item 10, finding 5; R-1292): 128 random bits written as 26 characters of the Crockford base-32 alphabet
/// in groups of five, shown to the reporter once and stored only as a keyed hash of its normal form. Reading it back forgives case, spaces, dashes and the letters a
/// person may confuse with digits (O for 0, I and L for 1).
/// </summary>
public static class AnonymousCodes
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Length = 26;

    /// <summary>A new code: its display form (groups of five) and its normal form (what is hashed).</summary>
    public static (string Display, string Normal) New()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var normal = Encode(bytes);
        return (Group(normal), normal);
    }

    public static string Encode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var b = new StringBuilder(Length);
        var buffer = 0;
        var bits = 0;
        foreach (var x in bytes)
        {
            buffer = (buffer << 8) | x;
            bits += 8;
            while (bits >= 5)
            {
                b.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            b.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return b.ToString();
    }

    public static string Group(string normal)
    {
        ArgumentNullException.ThrowIfNull(normal);
        return string.Join('-', normal.Chunk(5).Select(c => new string(c)));
    }

    /// <summary>The normal form of what a person typed, or null when it cannot be a code.</summary>
    public static string? Normalize(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed) || typed.Length > 64)
        {
            return null;
        }

        var b = new StringBuilder(Length);
        foreach (var ch in typed.ToUpperInvariant())
        {
            if (ch is '-' or ' ')
            {
                continue;
            }

            var c = ch switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => ch,
            };
            if (!Alphabet.Contains(c, StringComparison.Ordinal))
            {
                return null;
            }

            b.Append(c);
        }

        return b.Length == Length ? b.ToString() : null;
    }

    /// <summary>What the reporter sees of their report: received (first stage, not yet moved), in progress, or closed. Never an outcome or a name.</summary>
    public static string Status(string caseStatus, bool firstStage) => caseStatus switch
    {
        CaseStatuses.Closed or CaseStatuses.Withdrawn or CaseStatuses.Decided => "closed",
        CaseStatuses.Open when firstStage => "received",
        _ => "in_progress",
    };
}

/// <summary>
/// When a closed or withdrawn case's content is destroyed (slice S1.72b Build item 12, finding 12; R-1296): the customer's number of months after it was closed
/// (<c>hrm.erl.closed_case_retention_months</c>, no default: 0 never purges), never while the case is on legal hold, never while it is open (AS-4: the period is the
/// customer's, confirmed by a professional).
/// </summary>
public static class CaseRetentionRules
{
    public static bool PurgeDue(string status, DateTimeOffset? closedAt, bool onHold, bool purged, int months, DateTimeOffset now) =>
        months > 0 && !purged && !onHold && (status is CaseStatuses.Closed or CaseStatuses.Withdrawn) && closedAt is { } closed && closed.AddMonths(months) <= now;
}

/// <summary>
/// The CSV of a case export (slice S1.72b Build item 12, BR-14): the watermark first (case number, who asked, who approved, when and the case-specific reason, each a
/// line starting with <c>#</c>), then one row per note in number order. A value that a spreadsheet would run as a formula (starting with =, +, -, @, a tab or a
/// carriage return) is written with a leading apostrophe, as the kernel's export writers do.
/// </summary>
public static class CaseExportCsv
{
    public static readonly string[] Header = ["seq", "kind", "captured_at", "author", "text", "files", "hash"];

    public static byte[] Build(IReadOnlyList<string> watermark, IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(rows);
        var b = new StringBuilder();
        foreach (var line in watermark)
        {
            b.Append("# ").Append(Cell(line.Replace('\n', ' ').Replace('\r', ' '))).Append("\r\n");
        }

        b.Append(string.Join(',', Header)).Append("\r\n");
        foreach (var row in rows)
        {
            b.Append(string.Join(',', row.Select(Cell))).Append("\r\n");
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(b.ToString())];
    }

    public static string Cell(string? value)
    {
        var v = value ?? string.Empty;
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            v = "'" + v;
        }

        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 || v.StartsWith(' ') ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }

    public static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
