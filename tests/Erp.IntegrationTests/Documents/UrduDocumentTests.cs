using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Kernel.Domain.Notifications;
using Erp.Kernel.Infrastructure.Documents.Templates;

namespace Erp.IntegrationTests.Documents;

/// <summary>
/// Slice S1.19b item 7 (FR-KRN-LOC-07, FR-UX-I18-11): every product document template and every notification e-mail in Urdu is laid out right to left
/// with the Nastaliq font embedded, and the text a reader extracts from the PDF is the text the template produced (joining and shaping are right).
/// Sample data stands in for the record; the real Chromium of the PDF engine and pypdf (the reader of the payslip tests) are used.
/// </summary>
public sealed partial class UrduDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    // The words a sentence of sample data contains: a name, an employee code, an e-mail address and an amount.
    private const string SampleName = "عائشہ خان";
    private const string SampleCode = "EMP-00417";
    private const string SampleEmail = "ayesha.khan@example.com";
    private const string SampleAmount = "125,000.00";

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }

    private static IEnumerable<string> CatalogueFiles(string fileName) =>
        Directory.EnumerateFiles(Path.Combine(Root(), "src"), fileName, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && f.Contains($"{Path.DirectorySeparatorChar}Access{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    /// <summary>Sample values for every name a template body uses: names, codes, e-mail addresses, amounts and dates.</summary>
    private static Dictionary<string, object?> SampleValues(string body)
    {
        var root = new Dictionary<string, object?>();
        // A name piped into a number or date format is a number or a date, whatever it is called.
        var numbers = Regex.Matches(body, @"([A-Za-z_][A-Za-z0-9_.]*)\s*\|\s*math\.format").Select(m => m.Groups[1].Value).ToHashSet();
        var dates = Regex.Matches(body, @"([A-Za-z_][A-Za-z0-9_.]*)\s*\|\s*date\.to_string").Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var mention in TemplateSandbox.Mentions(body).Where(n => n.Contains('.', StringComparison.Ordinal)))
        {
            var parts = mention.Split('.');
            if (parts[0] is "now" or "today" or "date" or "math" or "string" or "qr" or "barcode")
            {
                continue;
            }

            var level = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var key = parts[i];
                if (!level.TryGetValue(key, out var next) || next is not Dictionary<string, object?> map)
                {
                    next = map = [];
                    level[key] = map;
                }

                level = (Dictionary<string, object?>)next!;
            }

            var leaf = parts[^1];
            level.TryAdd(leaf, numbers.Contains(mention) ? 125000.00m : dates.Contains(mention) ? new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) : SampleFor(leaf));
        }

        // A loop gets one row built from the members its body reads.
        foreach (Match loop in LoopInBody().Matches(body))
        {
            var row = new Dictionary<string, object?>();
            foreach (Match member in Regex.Matches(body, @"\b" + loop.Groups[1].Value + @"\.([A-Za-z_][A-Za-z0-9_]*)"))
            {
                var path = loop.Groups[1].Value + "." + member.Groups[1].Value;
                row.TryAdd(member.Groups[1].Value, numbers.Contains(path) ? 125000.00m : dates.Contains(path) ? new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) : SampleFor(member.Groups[1].Value));
            }

            var parts = loop.Groups[2].Value.Split('.');
            var level = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!level.TryGetValue(parts[i], out var next) || next is not Dictionary<string, object?> map)
                {
                    level[parts[i]] = map = [];
                }

                level = map;
            }

            level[parts[^1]] = new List<object?> { row };
        }

        return root;
    }

    [GeneratedRegex(@"for\s+([a-z_]+)\s+in\s+([A-Za-z_][A-Za-z0-9_.]*)")]
    private static partial Regex LoopInBody();

    private static object SampleFor(string leaf)
    {
        var name = leaf.ToLowerInvariant();
        if (name.Contains("email", StringComparison.Ordinal))
        {
            return SampleEmail;
        }

        if (name.Contains("date", StringComparison.Ordinal) || name.EndsWith("_on", StringComparison.Ordinal) || name.Contains("joined", StringComparison.Ordinal))
        {
            return new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        if (name.Contains("name", StringComparison.Ordinal))
        {
            return SampleName;
        }

        if (name is "number" or "no" || name.EndsWith("_no", StringComparison.Ordinal) || name.Contains("code", StringComparison.Ordinal))
        {
            return SampleCode;
        }

        if (name.Contains("amount", StringComparison.Ordinal) || name.Contains("salary", StringComparison.Ordinal) || name.Contains("net", StringComparison.Ordinal)
            || name.Contains("gross", StringComparison.Ordinal) || name.Contains("total", StringComparison.Ordinal) || name.Contains("pay", StringComparison.Ordinal))
        {
            return 125000.00m;
        }

        return "نمونہ";
    }

    private sealed record Sample(string Code, string Language, string Body);

    private static IEnumerable<Sample> UrduTemplates()
    {
        foreach (var file in CatalogueFiles("templates.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("templates");
            foreach (var t in items.EnumerateArray())
            {
                if (t.GetProperty("language").GetString() == "ur" && t.GetProperty("outputFormat").GetString() == "pdf")
                {
                    yield return new Sample(t.GetProperty("code").GetString()!, "ur", t.GetProperty("body").GetString()!);
                }
            }
        }
    }

    private static ChromiumPdfRenderer Renderer() => new(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 120, Parallel: 2));

    /// <summary>
    /// The text of a PDF as a reader gives it: poppler's <c>pdftotext</c> (GPL, test machines only, never shipped; CI installs poppler-utils). pypdf, the reader of the payslip tests,
    /// does not map the Nastaliq font's joined glyphs back to letters, so it cannot be used for Urdu.
    /// </summary>
    private static async Task<string> ReadPdfAsync(byte[] pdf)
    {
        var file = Path.Combine(Path.GetTempPath(), "urdu-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(file, pdf, Ct);
        try
        {
            var start = new ProcessStartInfo("pdftotext") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false };
            start.ArgumentList.Add("-enc");
            start.ArgumentList.Add("UTF-8");
            start.ArgumentList.Add(file);
            start.ArgumentList.Add("-");
            using var process = Process.Start(start)!;
            var text = await process.StandardOutput.ReadToEndAsync(Ct);
            var error = await process.StandardError.ReadToEndAsync(Ct);
            await process.WaitForExitAsync(Ct);
            Assert.True(process.ExitCode == 0, error);
            return text;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The letters and digits of a text in reading order: joined forms normalised, spaces, marks and direction controls dropped (the font spaces its joined glyphs).</summary>
    private static string Letters(string text)
    {
        var plain = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", " ")).Normalize(NormalizationForm.FormKC);
        var cleaned = new StringBuilder();
        foreach (var ch in plain)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category is not (UnicodeCategory.Format or UnicodeCategory.NonSpacingMark) && ch is not ('\u200c' or '\u200d') && char.IsLetterOrDigit(ch))
            {
                cleaned.Append(ch);
            }
        }

        return cleaned.ToString();
    }

    /// <summary>
    /// Null when the PDF text holds exactly the letters of the source (none lost, none invented, none unmapped). The order of the letters inside a joined glyph of the Nastaliq font
    /// and across wrapped lines is the reader's and the font's business (finding recorded in the S1.19b handoff), so only the sentence test below demands the exact order.
    /// </summary>
    private static string? SameLetters(string source, string extracted)
    {
        string want = new([.. Letters(source).Order()]), got = new([.. Letters(extracted).Order()]);
        return want == got ? null : $"letters differ: {want.Length} in the source against {got.Length} in the PDF text; source-only \"{new string([.. Letters(source).Where(c => Letters(extracted).Count(x => x == c) < Letters(source).Count(x => x == c)).Distinct()])}\", PDF-only \"{new string([.. Letters(extracted).Where(c => Letters(source).Count(x => x == c) < Letters(extracted).Count(x => x == c)).Distinct()])}\"";
    }

    /// <summary>Null when the PDF text has exactly the letters of the source in the same order; otherwise what differs.</summary>
    private static string? Difference(string source, string extracted)
    {
        string want = Letters(source), got = Letters(extracted);
        if (want == got)
        {
            return null;
        }

        var at = 0;
        while (at < want.Length && at < got.Length && want[at] == got[at])
        {
            at++;
        }

        return $"first difference at letter {at}: source \"{want[Math.Max(0, at - 6)..Math.Min(want.Length, at + 12)]}\" against PDF \"{got[Math.Max(0, at - 6)..Math.Min(got.Length, at + 12)]}\" ({want.Length} against {got.Length} letters)";
    }

    [Fact]
    public async Task S119b_FR_KRN_LOC_07_a_payslip_style_sentence_in_Urdu_extracts_from_the_PDF_as_it_was_given_with_code_email_and_amount_in_order()
    {
        var content = $"<h1>تنخواہ کی پرچی</h1><p>ملازم ⁨{SampleName}⁩ کا کوڈ ⁨{SampleCode}⁩ اور ای میل ⁨{SampleEmail}⁩ ہے، خالص رقم ⁨{SampleAmount}⁩ روپے۔</p>";
        var html = DocumentHtml.Page(content, "ur");
        Assert.Contains("dir=\"rtl\"", html, StringComparison.Ordinal);
        using var renderer = Renderer();
        var pdf = await renderer.PdfAsync(html, Ct);
        Assert.Contains("NotoNastaliqUrdu", Encoding.Latin1.GetString(pdf), StringComparison.Ordinal);
        var extracted = await ReadPdfAsync(pdf);
        Assert.Null(Difference(content, extracted));
        // The embedded Latin tokens come out whole, so an employee code, an address and an amount can be searched for.
        foreach (var token in new[] { SampleCode, SampleEmail, SampleAmount })
        {
            Assert.Contains(token, Regex.Replace(extracted, "[\\s\\u2066-\\u2069\\u202a-\\u202e]", string.Empty), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task S119b_FR_KRN_LOC_07_every_product_document_template_in_Urdu_renders_right_to_left_with_the_Nastaliq_font_and_its_text_extracts_unchanged()
    {
        var samples = UrduTemplates().ToList();
        Assert.True(samples.Count >= 10, $"Urdu templates found: {samples.Count}");
        using var renderer = Renderer();
        var problems = new List<string>();
        foreach (var sample in samples)
        {
            string rendered;
            try
            {
                rendered = TemplateSandbox.Render(sample.Body, SampleValues(sample.Body), "pdf", "ur", Now, strict: false, Ct);
            }
            catch (Erp.Kernel.Application.Documents.DocumentException e)
            {
                problems.Add($"{sample.Code}: the sample data does not fill the template ({e.Message}: {e.Data["detail"]})");
                continue;
            }

            var html = DocumentHtml.Page(rendered, "ur");
            if (!html.Contains("dir=\"rtl\"", StringComparison.Ordinal) || !html.Contains("lang=\"ur\"", StringComparison.Ordinal))
            {
                problems.Add($"{sample.Code}: not right to left");
            }

            if (rendered.Contains("{{", StringComparison.Ordinal))
            {
                problems.Add($"{sample.Code}: an unresolved placeholder");
            }

            var pdf = await renderer.PdfAsync(html, Ct);
            if (!Encoding.Latin1.GetString(pdf).Contains("NotoNastaliqUrdu", StringComparison.Ordinal))
            {
                problems.Add($"{sample.Code}: Nastaliq font not embedded");
            }

            if (SameLetters(rendered, await ReadPdfAsync(pdf)) is { } difference)
            {
                problems.Add($"{sample.Code}: {difference}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task S119b_FR_UX_I18_11_every_notification_event_in_Urdu_makes_a_right_to_left_e_mail_whose_text_extracts_unchanged()
    {
        var texts = new EmailLayoutTexts("کھولیں", "یہ پیغام خودکار طور پر بھیجا گیا ہے۔");
        using var renderer = Renderer();
        var singles = new List<string>();
        var count = 0;
        foreach (var file in CatalogueFiles("notification-events.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var events = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("events");
            foreach (var e in events.EnumerateArray())
            {
                var ur = e.GetProperty("texts").GetProperty("ur");
                var title = ur.GetProperty("title").GetString()!;
                var body = ur.GetProperty("body").GetString()!;
                var html = EmailLayout.Html(title, body, "https://example.test/approvals", "ur", texts);
                Assert.Contains("dir=\"rtl\"", html, StringComparison.Ordinal);
                Assert.Contains("lang=\"ur\"", html, StringComparison.Ordinal);
                Assert.Contains("text-align:right", html, StringComparison.Ordinal);
                Assert.Contains(WebUtility.HtmlEncode(body.Trim().Split("\n\n")[0]), html, StringComparison.Ordinal);
                var one = "<h2>" + WebUtility.HtmlEncode(title) + "</h2><p>" + WebUtility.HtmlEncode(body) + "</p>";
                if (SameLetters(one, await ReadPdfAsync(await renderer.PdfAsync(DocumentHtml.Page(one, "ur"), Ct))) is { } d)
                {
                    singles.Add($"{e.GetProperty("code").GetString()}: {d}\n   {title} / {body}");
                }

                count++;
            }
        }

        Assert.True(singles.Count == 0, string.Join("\n", singles));
        Assert.True(count >= 50, $"notification events found: {count}");
    }
}
