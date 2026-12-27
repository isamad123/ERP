using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Project timesheets record time only (slice S1.90, R-2730; D-43, FR-HRM-USL-06 is Later): pay, attendance and journals never read them, and no table of theirs has room for money.
/// </summary>
[Trait("Requirement", "FR-HRM-ATT-22")]
public sealed partial class TimesheetTests
{
    private static readonly string[] Areas = ["Payroll", "Compensation", "Attendance", "Leave", "Relations", "Performance"];

    [Fact]
    public void FR_HRM_ATT_22_pay_attendance_and_journals_never_read_a_timesheet()
    {
        var hrm = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        var files = Directory.GetDirectories(hrm, "Erp.Hrm.*").Where(p => !p.EndsWith("Contracts", StringComparison.Ordinal))
            .SelectMany(project => Areas.Select(a => Path.Combine(project, a))).Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)).Where(f => Path.GetFileName(f) != "AttendanceServices.cs").ToList(); // it registers them
        Assert.True(files.Count > 200, $"only {files.Count} files found: the folders have moved");
        var found = files.Where(f => Named().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ToList();
        Assert.True(found.Count == 0, "Timesheets feed neither pay nor attendance (R-2730): " + string.Join(", ", found));
    }

    [Fact]
    public void FR_HRM_ATT_22_only_their_own_migrations_name_the_tables_and_none_holds_an_amount()
    {
        var root = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        var naming = Directory.GetFiles(Path.Combine(root, "Erp.Hrm.Infrastructure", "Migrations"), "*.sql").Where(f => Named().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["V202612240427__hrm__design_s1_90.sql", "V202612240457__hrm__functions_s1_90.sql"], naming);

        var entities = Directory.GetFiles(Path.Combine(root, "Erp.Hrm.Domain", "Generated"), "Timesheet*.g.cs");
        Assert.Equal(6, entities.Length);
        Assert.All(entities, f => Assert.DoesNotMatch("decimal|double|float|Currency", File.ReadAllText(f)));
    }

    [GeneratedRegex("timesheet", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Named();
}
