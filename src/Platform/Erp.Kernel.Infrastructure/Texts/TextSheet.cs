using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Erp.Kernel.Contracts.Texts;

namespace Erp.Kernel.Infrastructure.Texts;

/// <summary>One row of a text sheet: the texts in force a person may have changed (null = the cell was empty) and the Urdu review date.</summary>
internal sealed record SheetRow(string Catalogue, string Key, string? English, string? Urdu, DateOnly? ReviewedOn);

/// <summary>
/// The spreadsheet of the text overrides (slice S1.19c Build item 12): columns Catalogue, Key, English (shipped), Urdu (shipped), English (in force),
/// Urdu (in force), Urdu reviewed on. Written as xlsx or csv; read back from either, matching a row by catalogue and key. Nothing outside the
/// product (no library): an xlsx is a zip of two XML parts.
/// </summary>
internal static class TextSheetFormat
{
    public static readonly string[] Headers = ["Catalogue", "Key", "English (shipped)", "Urdu (shipped)", "English (in force)", "Urdu (in force)", "Urdu reviewed on"];

    public static TextSheet Write(IEnumerable<TextEntry> entries, string format, string watermark)
    {
        var rows = entries.Select(e => new[]
        {
            new Itg.ExportCell(e.Catalogue, false), new Itg.ExportCell(e.Key, false),
            new Itg.ExportCell(e.En.Shipped, false), new Itg.ExportCell(e.Ur.Shipped, false),
            new Itg.ExportCell(e.En.Override ?? e.En.Shipped, false), new Itg.ExportCell(e.Ur.Override ?? e.Ur.Shipped, false),
            new Itg.ExportCell(e.Ur.ReviewedOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), false),
        }).ToList();
        var csv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var content = csv ? Utf8Bom(Itg.ExportWriters.Csv(watermark, Headers, rows)) : Itg.ExportWriters.Xlsx(watermark, Headers, rows);
        return new TextSheet(content, csv ? "texts.csv" : "texts.xlsx", csv ? Itg.ExportWriters.CsvType : Itg.ExportWriters.XlsxType);
    }

    private static byte[] Utf8Bom(byte[] content) => content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB ? content : [0xEF, 0xBB, 0xBF, .. content];

    /// <summary>The rows of a sheet; null when the file is not a text sheet.</summary>
    public static IReadOnlyList<SheetRow>? Read(byte[] file, string fileName)
    {
        List<string?[]>? table;
        try
        {
            table = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? Csv(file) : Xlsx(file);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or IOException or ArgumentException)
        {
            return null;
        }

        var header = table.FindIndex(r => r.Length >= 6 && string.Equals(r[0]?.Trim(), Headers[0], StringComparison.OrdinalIgnoreCase) && string.Equals(r[1]?.Trim(), Headers[1], StringComparison.OrdinalIgnoreCase));
        if (header < 0)
        {
            return null;
        }

        var result = new List<SheetRow>();
        foreach (var r in table.Skip(header + 1))
        {
            var catalogue = r.ElementAtOrDefault(0)?.Trim();
            var key = r.ElementAtOrDefault(1)?.Trim();
            if (string.IsNullOrEmpty(catalogue) && string.IsNullOrEmpty(key))
            {
                continue;
            }

            DateOnly? reviewed = DateOnly.TryParseExact(r.ElementAtOrDefault(6)?.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
            result.Add(new SheetRow(catalogue ?? string.Empty, key ?? string.Empty, Unprotect(r.ElementAtOrDefault(4)), Unprotect(r.ElementAtOrDefault(5)), reviewed));
        }

        return result;
    }

    /// <summary>The writer puts an apostrophe before a text that starts like a formula; the reader takes it off again.</summary>
    private static string? Unprotect(string? text) =>
        text is { Length: > 1 } && text[0] == '\'' && text[1] is '=' or '+' or '-' or '@' ? text[1..] : text;

    private static List<string?[]> Csv(byte[] file)
    {
        var text = Encoding.UTF8.GetString(file).TrimStart('﻿');
        var rows = new List<string?[]>();
        var row = new List<string?>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
            {
                cell.Append(c);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add([.. row]);
        }

        return rows;
    }

    private static List<string?[]> Xlsx(byte[] file)
    {
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is { } sst)
        {
            using var s = sst.Open();
            shared = [.. XDocument.Load(s).Descendants().Where(e => e.Name.LocalName == "si").Select(si => string.Concat(si.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value)))];
        }

        var sheet = zip.GetEntry("xl/worksheets/sheet1.xml") ?? throw new InvalidDataException("no sheet");
        using var stream = sheet.Open();
        var rows = new List<string?[]>();
        foreach (var r in XDocument.Load(stream).Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new List<string?>();
            foreach (var c in r.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var column = Column(c.Attribute("r")?.Value);
                while (cells.Count < column)
                {
                    cells.Add(null);
                }

                var type = c.Attribute("t")?.Value;
                var value = type switch
                {
                    "inlineStr" => string.Concat(c.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value)),
                    "s" => int.TryParse(c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value, out var index) && index >= 0 && index < shared.Count ? shared[index] : null,
                    _ => c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value,
                };
                cells.Add(value);
            }

            rows.Add([.. cells]);
        }

        return rows;
    }

    /// <summary>Zero-based column of a reference such as <c>C7</c>.</summary>
    private static int Column(string? reference)
    {
        var n = 0;
        foreach (var ch in reference ?? string.Empty)
        {
            if (!char.IsAsciiLetter(ch))
            {
                break;
            }

            n = (n * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return Math.Max(0, n - 1);
    }
}
