using System.Net;
using System.Text;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>
/// The allow-list HTML sanitiser of posting texts (slice S1.66 Build item 2; FR-HRM-REC-02, REC-03; R-695). A posting's description is sanitised when it is
/// written and again every time it leaves the server for the public careers page (an architecture test checks that every public output goes through
/// <see cref="Sanitize"/>). Kept: <c>p br strong b em i u ul ol li h3 h4 a</c>; an <c>a</c> keeps only an <c>http</c>, <c>https</c> or <c>mailto</c> address and gets
/// <c>rel="nofollow noopener noreferrer"</c>; every other attribute (style, event handlers, classes) is dropped. Script-like elements are removed with their
/// content, any other element is removed and its text kept. Text is decoded once and encoded again, so the result holds no markup but the kept tags, and the
/// tags are balanced. No third-party parser (D-09: nothing to add to the dependency register); the rules are deliberately narrow.
/// </summary>
public static class RichText
{
    public const int MaxLength = 20_000;

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "p", "br", "strong", "b", "em", "i", "u", "ul", "ol", "li", "h3", "h4", "a" };

    private static readonly HashSet<string> DropWithContent = new(StringComparer.Ordinal)
    {
        "script", "style", "iframe", "object", "embed", "svg", "math", "template", "noscript", "textarea", "select", "title", "head", "xmp", "noembed", "noframes", "plaintext", "frameset", "frame",
    };

    /// <summary>The sanitised HTML of <paramref name="html"/> (empty for null).</summary>
    public static string Sanitize(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        var s = html.Length > MaxLength * 2 ? html[..(MaxLength * 2)] : html;
        var output = new StringBuilder(s.Length);
        var open = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            var lt = s.IndexOf('<', i);
            if (lt < 0)
            {
                Text(output, s[i..]);
                break;
            }

            if (lt > i)
            {
                Text(output, s[i..lt]);
            }

            if (string.CompareOrdinal(s, lt, "<!--", 0, 4) == 0)
            {
                var end = s.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 3;
                continue;
            }

            var close = TagEnd(s, lt + 1);
            if (close < 0)
            {
                output.Append("&lt;"); // a '<' that starts no tag is text; scanning goes on after it
                i = lt + 1;
                continue;
            }

            var body = s[(lt + 1)..close];
            i = close + 1;
            if (body.Length == 0 || body[0] is '!' or '?')
            {
                continue; // doctype, processing instruction
            }

            var closing = body[0] == '/';
            var name = Name(closing ? body[1..] : body);
            if (name.Length == 0)
            {
                Text(output, "<" + body + ">");
                continue;
            }

            if (DropWithContent.Contains(name))
            {
                if (!closing)
                {
                    i = SkipElement(s, i, name);
                }

                continue;
            }

            if (!Allowed.Contains(name))
            {
                continue;
            }

            if (name == "br")
            {
                if (!closing)
                {
                    output.Append("<br>");
                }

                continue;
            }

            if (closing)
            {
                var at = open.LastIndexOf(name);
                if (at < 0)
                {
                    continue;
                }

                for (var k = open.Count - 1; k >= at; k--)
                {
                    output.Append("</").Append(open[k]).Append('>');
                }

                open.RemoveRange(at, open.Count - at);
                continue;
            }

            if (name == "a")
            {
                var href = SafeHref(body);
                output.Append(href is null ? "<a>" : "<a href=\"" + WebUtility.HtmlEncode(href) + "\" rel=\"nofollow noopener noreferrer\">");
            }
            else
            {
                output.Append('<').Append(name).Append('>');
            }

            open.Add(name);
            if (output.Length > MaxLength)
            {
                break;
            }
        }

        for (var k = open.Count - 1; k >= 0; k--)
        {
            output.Append("</").Append(open[k]).Append('>');
        }

        return output.ToString();
    }

    /// <summary>The plain text of a description (tags removed, entities decoded), for search and summaries.</summary>
    public static string PlainText(string? html)
    {
        var clean = Sanitize(html);
        var text = new StringBuilder(clean.Length);
        var inTag = false;
        foreach (var ch in clean)
        {
            if (ch == '<')
            {
                inTag = true;
                text.Append(' ');
            }
            else if (ch == '>')
            {
                inTag = false;
            }
            else if (!inTag)
            {
                text.Append(ch);
            }
        }

        return string.Join(' ', WebUtility.HtmlDecode(text.ToString()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static void Text(StringBuilder output, string text)
    {
        var decoded = WebUtility.HtmlDecode(text);
        foreach (var ch in decoded)
        {
            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                continue;
            }

            switch (ch)
            {
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                case '&': output.Append("&amp;"); break;
                case '"': output.Append("&quot;"); break;
                case '\'': output.Append("&#39;"); break;
                default: output.Append(ch); break;
            }
        }
    }

    /// <summary>The index of the '&gt;' that ends a tag starting at <paramref name="from"/>, quotes respected; -1 when there is none.</summary>
    private static int TagEnd(string s, int from)
    {
        char quote = '\0';
        for (var k = from; k < s.Length; k++)
        {
            var ch = s[k];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (ch == '>')
            {
                return k;
            }
            else if (ch == '<')
            {
                return -1;
            }
        }

        return -1;
    }

    private static string Name(string body)
    {
        var k = 0;
        while (k < body.Length && char.IsAsciiLetterOrDigit(body[k]))
        {
            k++;
        }

        return k == 0 || !char.IsAsciiLetter(body[0]) ? string.Empty : body[..k].ToLowerInvariant();
    }

    private static int SkipElement(string s, int from, string name)
    {
        var at = from;
        while (true)
        {
            var end = s.IndexOf("</", at, StringComparison.Ordinal);
            if (end < 0)
            {
                return s.Length;
            }

            if (string.Compare(s, end + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (end + 2 + name.Length >= s.Length || !char.IsAsciiLetterOrDigit(s[end + 2 + name.Length])))
            {
                var gt = s.IndexOf('>', end);
                return gt < 0 ? s.Length : gt + 1;
            }

            at = end + 2;
        }
    }

    private static string? SafeHref(string body)
    {
        var at = body.IndexOf("href", StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            var before = at == 0 ? ' ' : body[at - 1];
            var k = at + 4;
            while (k < body.Length && char.IsWhiteSpace(body[k]))
            {
                k++;
            }

            if (char.IsWhiteSpace(before) && k < body.Length && body[k] == '=')
            {
                k++;
                while (k < body.Length && char.IsWhiteSpace(body[k]))
                {
                    k++;
                }

                string raw;
                if (k < body.Length && body[k] is '"' or '\'')
                {
                    var q = body[k];
                    var end = body.IndexOf(q, k + 1);
                    raw = end < 0 ? body[(k + 1)..] : body[(k + 1)..end];
                }
                else
                {
                    var end = k;
                    while (end < body.Length && !char.IsWhiteSpace(body[end]))
                    {
                        end++;
                    }

                    raw = body[k..end];
                }

                var value = WebUtility.HtmlDecode(raw).Trim();
                var probe = new string([.. value.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c))]);
                if (probe.Length > 2000 || probe.Length != value.Length)
                {
                    return null;
                }

                if ((probe.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || probe.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    && Uri.TryCreate(probe, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    return uri.AbsoluteUri;
                }

                if (probe.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && probe.Length > 7 && probe.IndexOfAny([':', '/'], 7) < 0)
                {
                    return "mailto:" + probe[7..];
                }

                return null;
            }

            at = body.IndexOf("href", at + 4, StringComparison.OrdinalIgnoreCase);
        }

        return null;
    }
}
