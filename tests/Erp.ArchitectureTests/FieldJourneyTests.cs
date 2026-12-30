using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Field journeys never feed pay or discipline (slice S1.81a, CR-199 sections 4 and 5): the payroll and employee-relations code, in every layer and in the views they read, names neither the
/// journey tables nor their services.
/// </summary>
[Trait("Requirement", "CR-199")]
public sealed partial class FieldJourneyTests
{
    private static readonly string[] Areas = ["Payroll", "Relations"];

    [Fact]
    public void CR_199_payroll_and_relations_code_never_reads_a_field_journey()
    {
        var hrm = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        var files = Directory.GetDirectories(hrm, "Erp.Hrm.*")
            .SelectMany(project => Areas.Select(a => Path.Combine(project, a))).Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)).ToList();
        Assert.True(files.Count > 100, $"only {files.Count} files found: the payroll and relations folders have moved");
        Assert.All(Areas, a => Assert.Contains(files, f => f.Contains($"{Path.DirectorySeparatorChar}{a}{Path.DirectorySeparatorChar}", StringComparison.Ordinal)));

        var found = files.SelectMany(f => File.ReadAllLines(f).Select((text, i) => (File: Path.GetFileName(f), Line: i + 1, Text: text))).Where(l => Journey().IsMatch(l.Text))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.True(found.Count == 0, "Pay and discipline never read field journeys (CR-199): " + string.Join(Environment.NewLine, found));
    }

    [Fact]
    public void CR_199_no_database_view_or_function_but_the_journeys_own_rule_reads_the_journey_tables()
    {
        // A report view could carry a journey into pay or a case without either naming the table: nothing in the database but the table's own guard names it.
        var migrations = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Migrations");
        var naming = Directory.GetFiles(migrations, "*.sql").Where(f => Journey().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["V202612240418__hrm__design_s1_81a.sql", "V202612240448__hrm__functions_s1_81a.sql", "V202612241458__hrm__design_s1_121b.sql"], naming); // the last adds a column only (X1)
        Assert.DoesNotContain("create or replace", File.ReadAllText(Path.Combine(migrations, naming[^1]!)), StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"field_journey|FieldJourney", RegexOptions.CultureInvariant)]
    private static partial Regex Journey();
}
