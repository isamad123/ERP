using System.Text;
using Erp.Hrm.Application.Recruitment;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The shipped resume reader (slice S1.66b item 10, finding 4, R-935): a local, deterministic text extractor. A PDF's text comes from PdfPig (at most 20 pages), a .docx's
/// from its XML; an old binary .doc is not read (no suggestions, said plainly). The text is searched for an e-mail, a phone number, the customer's own identifier patterns and
/// the headings education, experience and skills. No external service and no model is called; everything it finds is a suggestion the recruiter confirms.
/// </summary>
internal sealed class LocalResumeParser : IResumeParser
{
    public const string Name = "local-1";
    private const int MaxPages = 20;

    public Task<ParsedResume> ParseAsync(string fileName, byte[] content, IReadOnlyList<string> idPatterns, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(idPatterns);
        cancellationToken.ThrowIfCancellationRequested();
        var text = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => PdfText(content),
            ".docx" => ResumeRules.DocxText(content),
            _ => null,
        };
        return Task.FromResult(string.IsNullOrWhiteSpace(text)
            ? new ParsedResume(Name, false, [])
            : new ParsedResume(Name, true, ResumeRules.Suggest(text, idPatterns)));
    }

    private static string? PdfText(byte[] content)
    {
        try
        {
            using var document = PdfDocument.Open(content);
            StringBuilder sb = new();
            var pages = 0;
            foreach (var page in document.GetPages())
            {
                if (++pages > MaxPages || sb.Length > ResumeRules.MaxTextLength)
                {
                    break;
                }

                sb.AppendLine(ContentOrderTextExtractor.GetText(page));
            }

            return sb.ToString();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or NotSupportedException or UglyToad.PdfPig.Core.PdfDocumentFormatException)
        {
            return null; // a file that cannot be read gives no suggestions
        }
    }
}
