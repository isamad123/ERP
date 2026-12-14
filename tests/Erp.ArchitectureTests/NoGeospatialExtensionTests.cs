using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// D-36 and FR-KRN-GEO-01 (slice S1.64a): distances and boundary tests are computed in the application (<c>IGeoService</c>); no migration, rule or SQL in the
/// code creates or uses a database geospatial extension or type, and no package for one is referenced.
/// </summary>
[Trait("Requirement", "FR-KRN-GEO-01")]
public sealed partial class NoGeospatialExtensionTests
{
    private static IEnumerable<string> Files(string folder, params string[] patterns) =>
        patterns.SelectMany(p => Directory.GetFiles(Path.Combine(RepositoryLayout.Root, folder), p, SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [Fact]
    public void D36_no_migration_or_rule_uses_a_geospatial_extension_or_type()
    {
        var sources = Files("src", "*.sql").Concat(Files("tools", "*.yaml")).Concat(Files("docs/data-design", "*.yaml")).Concat(Files("build", "*.sh", "*.sql")).ToList();
        Assert.NotEmpty(sources);
        var found = sources.Where(f => Banned().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(RepositoryLayout.Root, f)).ToList();
        Assert.True(found.Count == 0, "A database geospatial extension is not allowed (D-36): " + string.Join(", ", found));
    }

    [Fact]
    public void D36_no_project_references_a_geospatial_database_package()
    {
        var projects = Files("src", "*.csproj").Concat(Files("tools", "*.csproj")).Concat(Files("tests", "*.csproj")).ToList();
        Assert.NotEmpty(projects);
        var found = projects.Where(f => Packages().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(RepositoryLayout.Root, f)).ToList();
        Assert.True(found.Count == 0, "A geospatial database package is not allowed (D-36): " + string.Join(", ", found));
    }

    [Fact]
    public void D36_the_c_sharp_code_never_writes_geospatial_sql()
    {
        var code = Files("src", "*.cs").ToList();
        var found = code.Where(f => Banned().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(RepositoryLayout.Root, f)).ToList();
        Assert.True(found.Count == 0, "Geospatial SQL is not allowed (D-36): " + string.Join(", ", found));
    }

    // postgis and its family, the geometry and geography types, ST_ functions, earthdistance and cube (the other route to distances in PostgreSQL).
    [GeneratedRegex(@"\bpostgis\w*\b|\bearthdistance\b|create\s+extension[^;]*\bcube\b|\bgeography\s*\(|\bgeometry\s*\(|\bST_(Distance|DWithin|Contains|Within|Intersects|MakePoint|SetSRID|GeomFromText|Buffer)\b|\bll_to_earth\b|\bearth_distance\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Banned();

    [GeneratedRegex(@"Include=""(NetTopologySuite|Npgsql\.NetTopologySuite|Npgsql\.EntityFrameworkCore\.PostgreSQL\.NetTopologySuite|ProjNet)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Packages();
}
