using System.Text;
using System.Text.RegularExpressions;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One thing the parser found: the field it belongs to and its text values (a list for education, experience and skills).</summary>
public sealed record ResumeSuggestion(string Field, IReadOnlyList<string> Values, string? Kind = null);

/// <summary>The result of reading a resume: the suggestions and whether any text could be read at all.</summary>
public sealed record ParsedResume(string Parser, bool TextFound, IReadOnlyList<ResumeSuggestion> Suggestions);

/// <summary>
/// Reads the text of a resume file and makes suggestions (slice S1.66b item 10; finding 4). The shipped implementation is local and deterministic: no
/// external service and no model is called, and the recruiter or candidate always confirms (R-935). A better parser is a later adapter.
/// </summary>
public interface IResumeParser
{
    /// <summary>Reads <paramref name="content"/> (a file whose kind and scan were checked already). <paramref name="idPatterns"/> are the customer's own <c>kind=regular expression</c> lines.</summary>
    Task<ParsedResume> ParseAsync(string fileName, byte[] content, IReadOnlyList<string> idPatterns, CancellationToken cancellationToken);
}

/// <summary>Pure text rules of the local parser (no file reading): e-mail, phone, the customer's identifier patterns and the headings of education, experience and skills.</summary>
public static partial class ResumeRules
{
    public const int MaxItems = 20;
    public const int MaxItemLength = 200;
    public const int MaxTextLength = 200_000;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly string[] EducationHeadings = ["education", "qualification", "qualifications", "academic", "academics"];
    private static readonly string[] ExperienceHeadings = ["experience", "work experience", "employment", "employment history", "work history", "professional experience"];
    private static readonly string[] SkillHeadings = ["skills", "technical skills", "key skills", "core skills", "competencies"];

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, 250)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![\w])\+?\d[\d\s().\-]{6,18}\d(?![\w])", RegexOptions.CultureInvariant, 250)]
    private static partial Regex PhonePattern();

    /// <summary>Suggestions from the text of a resume. The identifier patterns are matched with a non-backtracking engine and a timeout; a pattern that is not valid is ignored.</summary>
    public static IReadOnlyList<ResumeSuggestion> Suggest(string text, IReadOnlyList<string> idPatterns)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(idPatterns);
        if (text.Length > MaxTextLength)
        {
            text = text[..MaxTextLength];
        }

        List<ResumeSuggestion> result = [];
        var email = EmailPattern().Match(text);
        if (email.Success && RecruitmentRules.NormalizeEmail(email.Value) is { } normal)
        {
            result.Add(new ResumeSuggestion("email", [normal]));
        }

        foreach (Match m in PhonePattern().Matches(text))
        {
            var digits = RecruitmentRules.PhoneDigits(m.Value);
            if (digits is { Length: >= 7 and <= 15 })
            {
                result.Add(new ResumeSuggestion("phone", [m.Value.Trim()]));
                break;
            }
        }

        foreach (var line in idPatterns)
        {
            var at = line.IndexOf('=', StringComparison.Ordinal);
            if (at <= 0 || at == line.Length - 1)
            {
                continue;
            }

            var kind = line[..at].Trim();
            try
            {
                var match = new Regex(line[(at + 1)..], RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout).Match(text);
                if (match.Success && match.Value.Length is > 0 and <= 40)
                {
                    result.Add(new ResumeSuggestion("nationalId", [match.Value], kind));
                    break;
                }
            }
            catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException or NotSupportedException)
            {
                // a pattern that cannot be used suggests nothing
            }
        }

        var sections = Sections(text);
        foreach (var (field, items) in sections)
        {
            if (items.Count > 0)
            {
                result.Add(new ResumeSuggestion(field, items));
            }
        }

        return result;
    }

    /// <summary>The lines under a known heading, up to the next heading, as simple lists (at most 20 items of 200 characters).</summary>
    public static IReadOnlyList<(string Field, List<string> Items)> Sections(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<(string Field, List<string> Items)> sections = [("education", []), ("experience", []), ("skills", [])];
        string? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = new string([.. raw.Where(c => !char.IsControl(c) || c == '\t')]).Trim().TrimStart('•', '-', '*', '·', '–').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var heading = Heading(line);
            if (heading is not null)
            {
                current = heading;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            var items = sections.First(s => s.Field == current).Items;
            if (items.Count < MaxItems)
            {
                items.Add(line.Length > MaxItemLength ? line[..MaxItemLength] : line);
            }
        }

        return sections;
    }

    private static string? Heading(string line)
    {
        var key = line.TrimEnd(':', '.').Trim().ToLowerInvariant();
        if (key.Length > 40)
        {
            return null;
        }

        return EducationHeadings.Contains(key, StringComparer.Ordinal) ? "education"
            : ExperienceHeadings.Contains(key, StringComparer.Ordinal) ? "experience"
            : SkillHeadings.Contains(key, StringComparer.Ordinal) ? "skills" : null;
    }

    /// <summary>The text of a .docx file (a ZIP of XML): the text runs of <c>word/document.xml</c>, a line break at each paragraph. Null when the file is not a readable .docx.</summary>
    public static string? DocxText(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(content), System.IO.Compression.ZipArchiveMode.Read);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null || entry.Length > 20_000_000)
            {
                return null;
            }

            using var stream = entry.Open();
            var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 20_000_000 };
            using var reader = System.Xml.XmlReader.Create(stream, settings);
            StringBuilder sb = new();
            var more = reader.Read();
            while (more && sb.Length < MaxTextLength)
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.NamespaceURI.EndsWith("wordprocessingml/2006/main", StringComparison.Ordinal))
                {
                    switch (reader.LocalName)
                    {
                        case "t":
                            sb.Append(reader.ReadElementContentAsString()); // leaves the reader on the next node
                            more = !reader.EOF;
                            continue;
                        case "tab":
                            sb.Append('\t');
                            break;
                        case "br":
                            sb.Append('\n');
                            break;
                    }
                }
                else if (reader.NodeType == System.Xml.XmlNodeType.EndElement && reader.LocalName == "p")
                {
                    sb.Append('\n');
                }

                more = reader.Read();
            }

            return sb.ToString();
        }
        catch (Exception e) when (e is InvalidDataException or System.Xml.XmlException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
