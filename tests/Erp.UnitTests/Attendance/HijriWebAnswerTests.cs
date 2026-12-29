using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>
/// The Hijri dates the server works out, handed to the page's test (G14 review, R-3752): the browser's calendar of each method must give the same day. The days lie between 2000 and July 2029,
/// where the Umm al-Qura tables of the server and of the browser agree.
/// </summary>
public sealed class HijriWebAnswerTests
{
    private static readonly string[] Days = ["2000-01-01", "2025-06-26", "2026-01-01", "2026-03-20", "2027-02-08", "2028-05-25", "2029-07-01"];

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public void FR_HRM_SSP_08_R3752_the_dates_the_page_is_tested_with_are_the_servers()
    {
        var rows = new[] { HijriDates.UmmAlQura, HijriDates.Tabular }.SelectMany(method => Days.Select(day =>
        {
            var h = HijriDates.Of(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), 0, method)!.Value;
            return new { day, method, year = h.Year, month = h.Month, dayOfMonth = h.Day };
        }));
        var now = JsonSerializer.Serialize(rows, Indented) + "\n";
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Erp.sln")))
        {
            root = root.Parent!;
        }

        var path = Path.Combine(root.FullName, "tests", "WebAnswers", "hijri-dates.json");
        if (Environment.GetEnvironmentVariable("ERP_WRITE_WEB_ANSWERS") == "1")
        {
            File.WriteAllText(path, now);
        }

        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), now);
    }
}
