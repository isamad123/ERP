using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Work-time trails never feed pay, discipline, reports or a wider audience (slice S1.81b, CR-199 Part B sections 4 and 5; R-1944): the payroll, attendance-result and employee-relations code
/// names neither the trail tables nor their services, no other module does, no database view or function but the trails' own guards reads them, and no baseline role but HR's and the line
/// manager's holds a trail permission.
/// </summary>
[Trait("Requirement", "CR-199")]
public sealed partial class TrailTests
{
    private static readonly string[] Areas = ["Payroll", "Relations", "Compensation", "Performance", "Compliance", "Separations"];

    [Fact]
    public void CR_199_payroll_and_relations_code_never_reads_a_trail()
    {
        var files = Directory.GetDirectories(Path.Combine(RepositoryLayout.Src, "Modules", "Hrm"), "Erp.Hrm.*")
            .SelectMany(project => Areas.Select(a => Path.Combine(project, a))).Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)).ToList();
        Assert.True(files.Count > 100, $"only {files.Count} files found: the folders have moved");
        Assert.All(Areas, a => Assert.Contains(files, f => f.Contains($"{Path.DirectorySeparatorChar}{a}{Path.DirectorySeparatorChar}", StringComparison.Ordinal)));
        Assert.Empty(Naming(files));
    }

    [Fact]
    public void CR_199_only_the_reviewed_places_of_hr_name_a_trail()
    {
        // The trails' own folders, what starts and ends a session (the punch, the event store), the privacy tools, the field-key list and the registration, and the list of hand-written fields that role rules are judged by (S1.84a: the name of the position field, never a trail); anything new here is a decision, not an accident.
        string[] reviewed =
        [
            "AttendanceEventStore.cs", "LocationCaptureService.cs", "LocationServices.cs", "LocationPurposeService.cs", "HrmPersonalData.cs", "PrivacyPlanner.cs", "WorkforceDirectory.cs", "LeaveRequestHandlers.cs", "HrmFieldResources.cs",
        ];
        var files = Directory.GetFiles(Path.Combine(RepositoryLayout.Src, "Modules", "Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !Built().IsMatch(f) && !f.Contains($"{Path.DirectorySeparatorChar}Trails{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !reviewed.Contains(Path.GetFileName(f), StringComparer.Ordinal)).ToList();
        Assert.Empty(Naming(files));
    }

    [Fact]
    public void CR_199_no_database_view_or_function_but_the_trails_own_reads_the_trail_tables()
    {
        var migrations = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Migrations");
        var naming = Directory.GetFiles(migrations, "*.sql").Where(f => Tables().IsMatch(File.ReadAllText(f))).ToList();
        Assert.Equal(["V202612241418__hrm__design_s1_81b.sql", "V202612241448__hrm__functions_s1_81b.sql", "V202612241458__hrm__design_s1_121b.sql", "V202612241548__hrm__functions_s1_81b_r1.sql"],
            naming.Select(Path.GetFileName).Order(StringComparer.Ordinal)); // s1_121b adds a column only (X1)
        var functions = string.Join('\n', naming.Where(f => !f.Contains("design_s1_81b", StringComparison.Ordinal)).Select(File.ReadAllText));
        Assert.DoesNotContain("create or replace view", functions, StringComparison.OrdinalIgnoreCase);
        Assert.All(Functions().Matches(functions).Select(m => m.Groups[1].Value), f => Assert.True(f.StartsWith("hrm.tg_trail_", StringComparison.Ordinal) || f == "hrm.drop_expired_trail_point_partitions", f));
    }

    [Fact]
    public void CR_199_R_1941_only_the_line_manager_and_the_hr_administrator_hold_a_trail_permission_in_the_baseline()
    {
        // Patterns count as what they expand to: the auditor's "hrm.*.read" must not reach a trail either.
        string[] codes = ["hrm.trails.read_person", "hrm.trails.read_team", "hrm.trails.assign", "hrm.trails.configure"];
        var held = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(RepositoryLayout.Src, "baseline-roles.json", SearchOption.AllDirectories).Where(f => !Built().IsMatch(f)))
        {
            using var roles = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var role in roles.RootElement.GetProperty("roles").EnumerateArray().Where(r => r.TryGetProperty("permissions", out _)))
            {
                var patterns = role.GetProperty("permissions").EnumerateArray().Select(p => "^" + string.Join(".*", p.GetString()!.Split('*').Select(Regex.Escape)) + "$").ToList();
                var given = codes.Where(c => patterns.Exists(p => Regex.IsMatch(c, p))).ToList();
                if (given.Count > 0)
                {
                    held[role.GetProperty("code").GetString()!] = string.Join(",", given);
                }
            }
        }

        Assert.Equal(["hr_admin", "line_manager"], held.Keys);
        Assert.Equal("hrm.trails.read_team", held["line_manager"]);
        Assert.Equal("hrm.trails.read_person,hrm.trails.assign,hrm.trails.configure", held["hr_admin"]);
    }

    private static List<string> Naming(IEnumerable<string> files) =>
        [.. files.SelectMany(f => File.ReadAllLines(f).Select((text, i) => (File: Path.GetFileName(f), Line: i + 1, Text: text))).Where(l => Trail().IsMatch(l.Text)).Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}")];

    [GeneratedRegex(@"hrm\.trails?[._""]|\bTrail(s\.|Session|Point|Gap|Assignment|Polic|Notice|Acknowledgement|Use|Protected|View|Rows|Gate|Coverage|Names|Permissions)|\bITrail", RegexOptions.CultureInvariant)]
    private static partial Regex Trail();

    [GeneratedRegex(@"\btrail_(policies|protected_members|assignments|assignment_members|notices|acknowledgements|use_acknowledgements|sessions|gaps|points)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Tables();

    [GeneratedRegex(@"create or replace function\s+([a-z_.]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Functions();

    [GeneratedRegex(@"[\\/](obj|bin)[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex Built();
}
