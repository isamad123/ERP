using System.Text.Json;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>One entry of the report catalogue (<c>Access/report-catalogue.json</c>): a standard report, or (from S1.51b) a dashboard tile.</summary>
public sealed record ReportCatalogueEntry(
    string Code, string Module, string Kind, string NameKey, string DescriptionKey, string Permission, string Api, string Source,
    IReadOnlyList<string> Filters, string ExportType, IReadOnlyList<string> ExportFormats, string Requirement, string Slice, string? ListedBy, string? Needs);

/// <summary>
/// The registry of the standard reports (slice S1.51a Build item 1, CR-106): what each report is called, which permission opens it, the address that runs it, the view it reads, its
/// filters and its export type. A module lists its reports in its own <c>report-catalogue.json</c>; this one is the HR module's. The registry only describes: each report's endpoint checks
/// the permission and the data scope again.
/// </summary>
public sealed class ReportCatalogue
{
    public const string ReportKind = "report";
    public const string TileKind = "tile";

    /// <summary>An indicator of the executive workspace listed as standard content (S1.69d, FR-HRM-RPT-08): aggregated, opened with the executive permission, never exported.</summary>
    public const string ExecutiveKind = "executive";

    public ReportCatalogue(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var entries = new List<ReportCatalogueEntry>();
        foreach (var e in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            var entry = new ReportCatalogueEntry(
                Text(e, "code"), Text(e, "module"), Text(e, "kind"), Text(e, "nameKey"), Text(e, "descriptionKey"), Text(e, "permission"), Text(e, "api"), Text(e, "source"),
                List(e, "filters"), Text(e, "exportType"), List(e, "exportFormats"), Text(e, "requirement"), Text(e, "slice"),
                e.TryGetProperty("listedBy", out var l) ? l.GetString() : null, e.TryGetProperty("needs", out var n) ? n.GetString() : null);
            if (entry.Kind is not (ReportKind or TileKind or ExecutiveKind))
            {
                throw new InvalidOperationException($"Catalogue entry {entry.Code}: kind {entry.Kind} is not report, tile or executive.");
            }

            if (entries.Exists(x => x.Code == entry.Code))
            {
                throw new InvalidOperationException($"Catalogue entry {entry.Code} is listed twice.");
            }

            entries.Add(entry);
        }

        Entries = entries;
    }

    public IReadOnlyList<ReportCatalogueEntry> Entries { get; }

    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new InvalidOperationException($"Catalogue entry has no {name}.");

    private static List<string> List(JsonElement e, string name) => [.. e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];
}
