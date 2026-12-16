using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One published posting as a job board reads it (slice S1.66d item 24; slice S1.66 finding 10): the public id, the sanitised text and the address of the careers page's own page for it.</summary>
public sealed record JobBoardPosting(string Id, string Title, string DescriptionHtml, string? Location, string? Department, string? EmploymentType, string Language, DateTimeOffset PublishedAt, DateTimeOffset? ClosesAt, string Url);

/// <summary>The document a board fetches: its content type and its text.</summary>
public sealed record JobBoardFeed(string ContentType, string Body);

/// <summary>
/// The adapter contract of job-board publishing (slice S1.66 finding 10, item 24): given the published postings, make the document a board takes. The shipped adapter is the file feed
/// (<see cref="FileFeedPublisher"/>): a JSON or XML document at a stable public address, so no board account and no credential is needed to start; a named board is a customer's configuration
/// and another adapter, never code in the product. An adapter sees nothing but <see cref="JobBoardPosting"/>: no candidate, application or requisition.
/// </summary>
public interface IJobBoardPublisher
{
    /// <summary>The adapter's code (<c>file_feed</c>).</summary>
    string Code { get; }

    /// <summary>The formats the adapter makes (<c>json</c>, <c>xml</c>).</summary>
    IReadOnlyList<string> Formats { get; }

    JobBoardFeed Build(IReadOnlyList<JobBoardPosting> postings, string format);
}

/// <summary>The file feed: every posting with its own id, in JSON or XML. Pure and deterministic; the XML is written by a writer, so no text can break out of an element.</summary>
public sealed class FileFeedPublisher : IJobBoardPublisher
{
    public string Code => "file_feed";

    public IReadOnlyList<string> Formats { get; } = ["json", "xml"];

    public JobBoardFeed Build(IReadOnlyList<JobBoardPosting> postings, string format)
    {
        ArgumentNullException.ThrowIfNull(postings);
        return format switch
        {
            "xml" => new JobBoardFeed("application/xml; charset=utf-8", Xml(postings)),
            _ => new JobBoardFeed("application/json; charset=utf-8", Json(postings)),
        };
    }

    private static string Json(IReadOnlyList<JobBoardPosting> postings) => JsonSerializer.Serialize(new
    {
        postings = postings.Select(p => new
        {
            id = p.Id, title = p.Title, description = p.DescriptionHtml, location = p.Location, department = p.Department, employmentType = p.EmploymentType, language = p.Language,
            publishedAt = p.PublishedAt, closesAt = p.ClosesAt, url = p.Url,
        }),
    }, JsonSerializerOptions.Web);

    private static string Xml(IReadOnlyList<JobBoardPosting> postings)
    {
        var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false), OmitXmlDeclaration = false, CheckCharacters = true };
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("postings");
            foreach (var p in postings)
            {
                writer.WriteStartElement("posting");
                writer.WriteAttributeString("id", p.Id);
                Element(writer, "title", p.Title);
                Element(writer, "description", p.DescriptionHtml);
                Element(writer, "location", p.Location);
                Element(writer, "department", p.Department);
                Element(writer, "employmentType", p.EmploymentType);
                Element(writer, "language", p.Language);
                Element(writer, "publishedAt", p.PublishedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                Element(writer, "closesAt", p.ClosesAt?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                Element(writer, "url", p.Url);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Element(XmlWriter writer, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        writer.WriteElementString(name, Strip(value));
    }

    /// <summary>Removes the characters XML 1.0 cannot carry (control characters, a lone surrogate); the writer would refuse them.</summary>
    private static string Strip(string value)
    {
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[i + 1], c))
            {
                text.Append(c).Append(value[++i]);
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
