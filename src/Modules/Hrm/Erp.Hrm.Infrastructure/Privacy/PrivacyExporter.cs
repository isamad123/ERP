using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The copy of a person's data of an approved access request (slice S1.53a Build item 1; GHR-05, PRV-10): one JSON file with every record every module holds about the
/// person (the sources leave out other people's data, secrets and restricted values, naming what they left out), readable by the person only (owner
/// <see cref="PrivacyCopyOwner"/>), and a PDF summary of what is held (counts and reasons, no values) on a vault entry of the system type <c>privacy_export</c>; both
/// expire (the job <c>hrm.retention_purge</c> destroys the files after the expiry day).
/// </summary>
internal sealed class PrivacyExporter(IPrintedPages pages, IAttachmentUploader uploader, IPersonalFiles files)
{
    public const string Format = "erp.privacy_export.v1";

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Texts = new(() =>
    {
        var all = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var language in new[] { "en", "ur" })
        {
            using var stream = typeof(PrivacyExporter).Assembly.GetManifestResourceStream($"Erp.Hrm.Privacy.{language}.json")
                ?? throw new InvalidOperationException($"The privacy texts ({language}) are not embedded.");
            all[language] = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        }

        return all;
    });

    /// <summary>The text of a key in a language (English when the language has none), with <c>{name}</c> values put in.</summary>
    public static string Text(string language, string key, params (string Name, string Value)[] values)
    {
        var texts = Texts.Value.GetValueOrDefault(language) ?? Texts.Value["en"];
        var text = texts.GetValueOrDefault(key) ?? Texts.Value["en"].GetValueOrDefault(key) ?? key;
        foreach (var (name, value) in values)
        {
            text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>Everything the sources hold about the subject, and the subject's files (names only; their contents are not copied).</summary>
    public static async Task<(IReadOnlyList<PersonalDataSection> Sections, IReadOnlyList<PersonalFile> Files)> GatherAsync(PrivacyPlanner planner, HrmPersonalData? hr, IPersonalFiles files, PrivacySubject subject, CancellationToken ct)
    {
        var sections = new List<PersonalDataSection>();
        foreach (var source in planner.Sources)
        {
            sections.Add(await source.ExportAsync(subject.Subject, ct).ConfigureAwait(false));
        }

        IReadOnlyList<PersonalFile> held = [];
        if (hr is not null)
        {
            var (owners, named) = await hr.FileReferencesAsync(subject.Subject, ct).ConfigureAwait(false);
            held = await files.ListAsync(owners, named, ct).ConfigureAwait(false);
        }

        return (sections, held);
    }

    /// <summary>The JSON copy (UTF-8, indented).</summary>
    public static byte[] Json(PrivacyRequest request, PrivacySubject subject, IReadOnlyList<PersonalDataSection> sections, IReadOnlyList<PersonalFile> held, DateTimeOffset now, DateOnly expiresOn)
    {
        var root = new JsonObject
        {
            ["format"] = Format,
            ["requestNo"] = request.RequestNo,
            ["personId"] = subject.Person.Id,
            ["personNo"] = subject.Person.PersonNo,
            ["generatedAt"] = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["expiresOn"] = expiresOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        var modules = new JsonArray();
        foreach (var section in sections)
        {
            var tables = new JsonArray();
            foreach (var t in section.Tables)
            {
                var withheld = new JsonObject();
                foreach (var (column, reason) in t.Withheld)
                {
                    withheld[column] = reason;
                }

                tables.Add(new JsonObject
                {
                    ["table"] = t.Table, ["category"] = t.Category, ["truncated"] = t.Truncated, ["withheld"] = withheld,
                    ["rows"] = new JsonArray([.. t.Rows.Select(r => (JsonNode)r.DeepClone())]),
                });
            }

            modules.Add(new JsonObject { ["module"] = section.Module, ["tables"] = tables });
        }

        root["modules"] = modules;
        root["files"] = new JsonArray([.. held.Select(f => (JsonNode)new JsonObject
        {
            ["fileName"] = f.FileName, ["documentType"] = f.DocumentType, ["ownerType"] = f.OwnerType, ["sizeBytes"] = f.SizeBytes,
            ["uploadedAt"] = f.UploadedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        })]);
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>The printable summary: what is held, per category and kind of record, how many values were left out, and the files. Every value shown is HTML-encoded.</summary>
    public static string Html(PrivacyRequest request, PrivacySubject subject, IReadOnlyList<PersonalDataSection> sections, IReadOnlyList<PersonalFile> held, string language, DateOnly expiresOn)
    {
        string T(string key, params (string, string)[] values) => WebUtility.HtmlEncode(Text(language, key, values));
        string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var person = subject.Person;
        var name = language == "ur" && !string.IsNullOrWhiteSpace(person.NameLocal)
            ? person.NameLocal!
            : string.Join(' ', new[] { person.FirstName, person.MiddleName, person.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)));
        var html = new StringBuilder();
        html.Append("<style>table{border-collapse:collapse;width:100%}th,td{border:1px solid #888;padding:3px 6px;text-align:start;font-size:11px}h1{font-size:18px}p{font-size:12px}</style>");
        html.Append("<h1>").Append(T("privacy.export.title", ("name", name + " (" + person.PersonNo + ")"))).Append("</h1>");
        html.Append("<p>").Append(T("privacy.export.request", ("number", request.RequestNo), ("date", Day(request.ReceivedOn)))).Append("</p>");
        html.Append("<p>").Append(T("privacy.export.expires", ("date", Day(expiresOn)))).Append("</p>");
        html.Append("<table><thead><tr><th>").Append(T("privacy.export.module")).Append("</th><th>").Append(T("privacy.export.category")).Append("</th><th>")
            .Append(T("privacy.export.table")).Append("</th><th>").Append(T("privacy.export.records")).Append("</th><th>").Append(T("privacy.export.withheld")).Append("</th></tr></thead><tbody>");
        foreach (var section in sections)
        {
            foreach (var t in Listed(section))
            {
                html.Append("<tr><td>").Append(WebUtility.HtmlEncode(section.Module)).Append("</td><td>").Append(T("privacy.category." + t.Category)).Append("</td><td>")
                    .Append(WebUtility.HtmlEncode(t.Table)).Append("</td><td>").Append(t.Rows.Count.ToString(CultureInfo.InvariantCulture));
                if (t.Truncated)
                {
                    html.Append(" — ").Append(T("privacy.export.truncated"));
                }

                html.Append("</td><td>");
                html.Append(t.Withheld.Count == 0 ? T("privacy.export.none") : string.Join("<br>", t.Withheld.Select(w => WebUtility.HtmlEncode(w.Key) + ": " + T(w.Value))));
                html.Append("</td></tr>");
            }
        }

        html.Append("</tbody></table><p>").Append(T("privacy.export.confidential")).Append("</p><h2 style=\"font-size:14px\">").Append(T("privacy.export.files")).Append("</h2>");
        if (held.Count == 0)
        {
            html.Append("<p>").Append(T("privacy.export.none")).Append("</p>");
        }
        else
        {
            html.Append("<table><thead><tr><th>").Append(T("privacy.export.file_name")).Append("</th><th>").Append(T("privacy.export.uploaded")).Append("</th></tr></thead><tbody>");
            foreach (var f in held)
            {
                html.Append("<tr><td>").Append(WebUtility.HtmlEncode(f.FileName)).Append("</td><td>").Append(Day(DateOnly.FromDateTime(f.UploadedAt.UtcDateTime))).Append("</td></tr>");
            }

            html.Append("</tbody></table>");
        }

        html.Append("<p>").Append(T("privacy.export.full_copy")).Append("</p>");
        return html.ToString();
    }

    /// <summary>Makes both files and stores them on the vault entry <paramref name="vaultEntryId"/> (committed before: the file mechanism checks the entry's access); answers the PDF's and the JSON's file ids.</summary>
    public async Task<(Guid Pdf, Guid Json, int Tables, int Rows)> StoreAsync(PrivacyPlanner planner, HrmPersonalData? hr, PrivacyRequest request, PrivacySubject subject, Guid vaultEntryId, string language,
        DateTimeOffset now, DateOnly expiresOn, CancellationToken ct)
    {
        var (sections, held) = await GatherAsync(planner, hr, files, subject, ct).ConfigureAwait(false);
        var json = Json(request, subject, sections, held, now, expiresOn);
        var pdf = await pages.PdfAsync(Html(request, subject, sections, held, language, expiresOn), language, landscape: false, ct).ConfigureAwait(false);
        var stamp = request.RequestNo.Replace('/', '-');
        var pdfInfo = await uploader.UploadAsync(new AttachmentUpload(VaultOwner, vaultEntryId, $"personal-data-{stamp}.pdf", pdf, PrivacyFlows.ExportDocumentType, expiresOn, true, null), ct).ConfigureAwait(false);
        // The full copy is the person's own only (review S1.53a finding 1): it is owned by the request, whose owner lets nobody but the person read it.
        var jsonInfo = await uploader.UploadAsync(new AttachmentUpload(PrivacyCopyOwner.Type, request.Id, $"personal-data-{stamp}.json", json, PrivacyFlows.ExportDocumentType, expiresOn, true, null), ct).ConfigureAwait(false);
        return (pdfInfo.Id, jsonInfo.Id, sections.Sum(s => Listed(s).Count()), sections.Sum(s => Listed(s).Sum(t => t.Rows.Count)));
    }

    /// <summary>What the summary and the numbers of the request name: HR can open them, so a confidential category is in the person's own data file only (S1.93, R-2844).</summary>
    private static IEnumerable<PersonalDataTable> Listed(PersonalDataSection section) => section.Tables.Where(t => !PrivacyPlanText.Confidential.Contains(t.Category));

    private const string VaultOwner = "hrm.employee_documents";
}
