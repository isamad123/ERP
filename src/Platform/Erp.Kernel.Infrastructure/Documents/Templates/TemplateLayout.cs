using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Kernel.Infrastructure.Documents.Templates;

/// <summary>
/// What a layout asks of the values it prints (review point R-3795): the signs that divide the fields on the line where a field stands, and the width of its column. Read from the text of the layout,
/// nothing is rendered; where the text does not say clearly which signs apply, all of the layout's do.
/// </summary>
public static partial class TemplateLayout
{
    /// <summary>The signs files use between fields; every other sign counts only where it stands alone between two fields.</summary>
    private const string Usual = ",;|\t^~\"";

    private const string Text = "\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'";

    /// <summary>The printed fields of a body with what each asks of its value.</summary>
    public static IReadOnlyList<TemplateFieldLimit> Limits(string body, IEnumerable<TemplateFieldDefinition> fields)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(fields);
        var declared = fields.ToList();
        var bound = TemplateSandbox.Bound(body);
        var everywhere = new HashSet<char>();
        var named = new HashSet<char>(); // the signs a body keeps under a name of its own, printed wherever the name stands
        var loose = Kept().IsMatch(body); // a captured or named piece of text is printed elsewhere: the signs of the whole layout apply
        var prints = new List<(string Path, HashSet<char> Signs, HashSet<char> Cleaned, int? Width)>();
        foreach (var line in Lines(Trimmed().Replace(body, m => m.Value.Contains('{', StringComparison.Ordinal) ? "{{" : "}}")))
        {
            var signs = new HashSet<char>();
            for (var i = 0; i < line.Count; i++)
            {
                var (text, isCode) = line[i];
                if (isCode)
                {
                    Signs(text, IsAssignment(text) ? named : signs);
                    continue;
                }

                var between = !text.Any(char.IsLetterOrDigit) && line.Take(i).Any(Prints) && line.Skip(i + 1).Any(Prints);
                signs.UnionWith(text.Where(c => between ? c is '\t' || !char.IsWhiteSpace(c) : Usual.Contains(c, StringComparison.Ordinal)));
            }

            everywhere.UnionWith(signs.Concat(named));
            for (var i = 0; i < line.Count; i++)
            {
                var (code, isCode) = line[i];
                if (!isCode || IsControl(code))
                {
                    continue;
                }

                var quoted = i > 0 && i < line.Count - 1 && !line[i - 1].IsCode && !line[i + 1].IsCode && line[i - 1].Text.EndsWith('"') && line[i + 1].Text.StartsWith('"');
                var mine = IsAssignment(code) ? everywhere : quoted ? ['"'] : Csv().IsMatch(code) ? [] : [.. signs, .. named];
                var cleaned = Replaced().Matches(code).SelectMany(m => Unescape(m.Groups[1].Value)).ToHashSet();
                int? width = Cut().IsMatch(code) ? null : Padded().Match(code) is { Success: true } pad ? int.Parse(pad.Groups[1].Value, CultureInfo.InvariantCulture) : null;
                foreach (var field in TemplateSandbox.UsedFields("{{" + code + "}}", declared, bound))
                {
                    prints.Add((field.Path, mine, cleaned, width));
                }
            }
        }

        return [.. prints.GroupBy(p => p.Path, StringComparer.Ordinal).Select(g => new TemplateFieldLimit(g.Key,
            string.Concat(g.SelectMany(p => (loose ? everywhere : p.Signs).Where(c => !p.Cleaned.Contains(c))).Distinct().Order()), g.Min(p => p.Width)))];
    }

    /// <summary>The pieces of each line of the output: literal text and code, in order. A line without code is left out.</summary>
    private static IEnumerable<List<(string Text, bool IsCode)>> Lines(string body)
    {
        var line = new List<(string Text, bool IsCode)>();
        var at = 0;
        foreach (var (start, length, code) in TemplateSandbox.Blocks(body).Append((body.Length, 0, null)))
        {
            var pieces = body[at..start].Split('\n');
            for (var i = 0; i < pieces.Length; i++)
            {
                if (i > 0)
                {
                    if (line.Exists(p => p.IsCode))
                    {
                        yield return line;
                    }

                    line = [];
                }

                if (pieces[i].Length > 0)
                {
                    line.Add((pieces[i], false));
                }
            }

            if (code is not null)
            {
                line.Add((code, true));
            }

            at = start + length;
        }

        if (line.Exists(p => p.IsCode))
        {
            yield return line;
        }
    }

    /// <summary>The signs a piece of code prints from its own texts; the texts it only searches, replaces or formats with are not printed.</summary>
    private static void Signs(string code, HashSet<char> into)
    {
        foreach (Match match in Literal().Matches(Arguments().Replace(code, " ")))
        {
            var text = Unescape(match.Value);
            into.UnionWith(text.Where(c => text.Any(char.IsLetterOrDigit) ? Usual.Contains(c, StringComparison.Ordinal) : c is '\t' || !char.IsWhiteSpace(c)));
        }
    }

    /// <summary>A block that steers and prints nothing; one that also holds another statement prints.</summary>
    private static bool IsControl(string code) => Control().IsMatch(code) && !Literal().Replace(code, string.Empty).Trim().Any(c => c is ';' or '\n');

    private static bool Prints((string Text, bool IsCode) piece) => piece.IsCode && !IsControl(piece.Text) && !IsAssignment(piece.Text);

    private static bool IsAssignment(string code) => Assignment().IsMatch(code);

    private static string Unescape(string literal)
    {
        var text = new StringBuilder();
        for (var i = 1; i < literal.Length - 1; i++)
        {
            text.Append(literal[i] != '\\' || i + 1 >= literal.Length - 1 ? literal[i] : literal[++i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', var c => c });
        }

        return text.ToString();
    }

    [GeneratedRegex(@"\s*\{\{[-~]|[-~]\}\}\s*", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Trimmed();

    [GeneratedRegex(@"\{\{[-~]?\s*(?:capture|func)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Kept();

    [GeneratedRegex(@"^\s*(?:if|else|for|end|while|case|when|break|continue|with|tablerow|ret)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Control();

    [GeneratedRegex(@"^\s*[A-Za-z_]\w*\s*=(?!=)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Assignment();

    [GeneratedRegex(Text, RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Literal();

    /// <summary>A function that takes its texts as instructions, with those texts.</summary>
    [GeneratedRegex(@"\b(?:string\.(?:replace(?:_first)?|remove(?:_first|_last)?|pad_left|pad_right|split|contains|starts_with|ends_with|literal)|regex\.\w+|\w+\.(?:format|to_string|parse))(?:\s+(?:" + Text + @"|\d+))+", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Arguments();

    [GeneratedRegex(@"\bstring\.(?:replace|remove)\s+(" + Text + ")", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Replaced();

    [GeneratedRegex(@"\|\s*csv\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Csv();

    [GeneratedRegex(@"\bstring\.pad_(?:left|right)\s+(\d{1,6})\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Padded();

    [GeneratedRegex(@"\bstring\.(?:slice1?|truncate)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Cut();
}
