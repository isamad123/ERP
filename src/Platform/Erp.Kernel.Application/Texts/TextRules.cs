using System.Text.RegularExpressions;

namespace Erp.Kernel.Application.Texts;

/// <summary>The three shipped catalogues a customer may reword (slice S1.19c, CR-127).</summary>
public static class TextCatalogues
{
    /// <summary>Screen texts of the web application: ICU messages (placeholders, plural and select forms).</summary>
    public const string Web = "web";

    /// <summary>Texts the server's answers carry as keys (problem titles, field errors): <c>{name}</c> placeholders only.</summary>
    public const string Server = "server";

    /// <summary>Labels of entities, fields and options: plain text, no placeholder.</summary>
    public const string Label = "label";

    public static readonly IReadOnlyList<string> All = [Web, Server, Label];

    public static readonly IReadOnlyList<string> Languages = ["en", "ur"];

    public const int KeyLength = 200;
    public const int ValueLength = 2000;
}

/// <summary>One argument of an ICU message: its kind (simple, plural, select, number, date, time, tag) and, for plural and select, the branch selectors.</summary>
public sealed record IcuArgument(string Kind, IReadOnlyList<string> Selectors);

/// <summary>
/// The placeholder rule of a text override (S1.19c Build item 10; the same check as <c>build/i18n_lib.py</c> of the completeness gate, S1.19a,
/// FR-UX-I18-08): an override keeps the arguments of the shipped text of the same language, and plural and select forms keep
/// their kind (a select keeps its branches). Pure; never reads a catalogue.
/// </summary>
public static partial class TextRules
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.\-]*$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"</?([A-Za-z][\w-]*)\s*/?>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex ServerPlaceholder();

    /// <summary>True for a key of a shipped catalogue as the product writes them (letters, digits, dot, underscore, hyphen; at most 200 characters).</summary>
    public static bool ValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= TextCatalogues.KeyLength && KeyPattern().IsMatch(key);

    /// <summary>The value after trimming, or null when it is empty, too long or holds a control character.</summary>
    public static string? CleanValue(string? value)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > TextCatalogues.ValueLength || text.Any(char.IsControl) ? null : text;
    }

    /// <summary>
    /// How <paramref name="value"/> differs from <paramref name="shipped"/> in placeholders, as plain sentences with the argument named
    /// (empty when they agree). An invalid ICU text is refused for the web catalogue; a label has no placeholder at all.
    /// </summary>
    public static IReadOnlyList<string> Differences(string catalogue, string shipped, string value)
    {
        ArgumentNullException.ThrowIfNull(shipped);
        ArgumentNullException.ThrowIfNull(value);
        switch (catalogue)
        {
            case TextCatalogues.Label:
                return value.Contains('{', StringComparison.Ordinal) || value.Contains('}', StringComparison.Ordinal) ? ["A label takes no placeholder or brace."] : [];
            case TextCatalogues.Server:
                var wanted = ServerPlaceholder().Matches(shipped).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
                var given = ServerPlaceholder().Matches(value).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
                return [.. wanted.Except(given).OrderBy(n => n, StringComparer.Ordinal).Select(n => $"The text is missing {{{n}}}"),
                    .. given.Except(wanted).OrderBy(n => n, StringComparer.Ordinal).Select(n => $"The text has {{{n}}} which the shipped text does not")];
            default:
                var (a, ea) = Signature(shipped);
                var (b, eb) = Signature(value);
                var result = new List<string>();
                result.AddRange(eb.Select(e => $"The text is not valid ICU: {e}"));
                // A shipped text that is itself odd is not the customer's fault: compare what can be compared.
                foreach (var name in a.Keys.Union(b.Keys).OrderBy(n => n, StringComparer.Ordinal))
                {
                    if (!b.TryGetValue(name, out var v))
                    {
                        result.Add($"The text is missing {{{name}}}");
                    }
                    else if (!a.TryGetValue(name, out var s))
                    {
                        result.Add($"The text has {{{name}}} which the shipped text does not");
                    }
                    else if (!string.Equals(s.Kind, v.Kind, StringComparison.Ordinal))
                    {
                        result.Add($"{{{name}}} is {s.Kind} in the shipped text and {v.Kind} in the new text");
                    }
                    else if (string.Equals(s.Kind, "select", StringComparison.Ordinal) && !s.Selectors.SequenceEqual(v.Selectors, StringComparer.Ordinal))
                    {
                        result.Add($"{{{name}}} select branches differ");
                    }
                }

                _ = ea;
                return result;
        }
    }

    /// <summary>The arguments of an ICU message and any syntax errors found (apostrophe quoting honoured the way ICU does).</summary>
    public static (Dictionary<string, IcuArgument> Arguments, List<string> Errors) Signature(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var args = new Dictionary<string, IcuArgument>(StringComparer.Ordinal);
        var errors = new List<string>();
        var n = message.Length;

        int Parse(int i, bool inBranch)
        {
            while (i < n)
            {
                var c = message[i];
                if (c == '\'')
                {
                    if (i + 1 < n && message[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    if (i + 1 < n && message[i + 1] is '{' or '}' or '<')
                    {
                        var j = message.IndexOf('\'', i + 1);
                        i = j < 0 ? n : j + 1;
                        continue;
                    }

                    i++;
                }
                else if (c == '{')
                {
                    i = Argument(i + 1);
                }
                else if (c == '}')
                {
                    if (inBranch)
                    {
                        return i;
                    }

                    errors.Add("unbalanced }");
                    i++;
                }
                else
                {
                    i++;
                }
            }

            return i;
        }

        int Argument(int i)
        {
            var j = i;
            while (j < n && message[j] is not (',' or '}'))
            {
                j++;
            }

            var name = message[i..j].Trim();
            if (name.Length == 0)
            {
                errors.Add("empty argument");
            }

            if (j >= n)
            {
                errors.Add("unclosed {");
                return n;
            }

            if (message[j] == '}')
            {
                args.TryAdd(name, new IcuArgument("simple", []));
                return j + 1;
            }

            var m = j + 1;
            while (m < n && message[m] is not (',' or '}'))
            {
                m++;
            }

            var kind = message[(j + 1)..m].Trim();
            if (kind is "plural" or "select" or "selectordinal")
            {
                if (m >= n || message[m] != ',')
                {
                    errors.Add($"{name}: no branches");
                    return n;
                }

                var i2 = m + 1;
                var selectors = new List<string>();
                while (true)
                {
                    while (i2 < n && char.IsWhiteSpace(message[i2]))
                    {
                        i2++;
                    }

                    if (i2 >= n)
                    {
                        errors.Add($"{name}: unclosed {{");
                        return n;
                    }

                    if (message[i2] == '}')
                    {
                        i2++;
                        break;
                    }

                    var s = i2;
                    while (i2 < n && !char.IsWhiteSpace(message[i2]) && message[i2] != '{')
                    {
                        i2++;
                    }

                    var selector = message[s..i2];
                    if (selector.StartsWith("offset:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    while (i2 < n && char.IsWhiteSpace(message[i2]))
                    {
                        i2++;
                    }

                    if (i2 >= n || message[i2] != '{')
                    {
                        errors.Add($"{name}: selector {selector} has no text");
                        return n;
                    }

                    selectors.Add(selector);
                    var end = Parse(i2 + 1, inBranch: true);
                    if (end >= n)
                    {
                        errors.Add($"{name}: unclosed branch {selector}");
                        return n;
                    }

                    i2 = end + 1;
                }

                if (!selectors.Contains("other"))
                {
                    errors.Add($"{name}: no 'other' branch");
                }

                args[name] = new IcuArgument(kind, [.. selectors.OrderBy(x => x, StringComparer.Ordinal)]);
                return i2;
            }

            // number, date, time: a format may follow
            var close = m;
            var depth = 1;
            while (close < n && depth > 0)
            {
                if (message[close] == '{')
                {
                    depth++;
                }
                else if (message[close] == '}')
                {
                    depth--;
                }

                close++;
            }

            args.TryAdd(name, new IcuArgument(kind, []));
            return close;
        }

        _ = Parse(0, inBranch: false);
        foreach (Match tag in TagPattern().Matches(message))
        {
            args.TryAdd("<" + tag.Groups[1].Value + ">", new IcuArgument("tag", []));
        }

        return (args, errors);
    }
}
