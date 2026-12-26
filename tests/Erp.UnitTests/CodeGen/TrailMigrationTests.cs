using Erp.CodeGen;

namespace Erp.UnitTests.CodeGen;

/// <summary>The files of slice S1.81b carry the Release 1.2 date and sort after every 1.0 and 1.1 file (CR-197 R-1890).</summary>
public sealed class TrailMigrationTests
{
    [Fact]
    public void S181b_CR199_the_trail_files_carry_the_release_1_2_date_and_sort_after_every_earlier_release()
    {
        var files = Generator.Generate(Root()).Files.Keys.Where(f => f.EndsWith(".sql", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)).ToList();
        var mine = files.Where(f => f.Contains("s1_81b", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, mine.Count); // S1.81b-r1 (R-2159) changes one rule after the first two were merged
        Assert.EndsWith("s1_81b_r1.sql", mine.Max(StringComparer.Ordinal), StringComparison.Ordinal);
        Assert.All(mine, f => Assert.StartsWith("V20261224", f, StringComparison.Ordinal));
        var earlier = files.Where(f => !f.StartsWith("V20261224", StringComparison.Ordinal)).Max(StringComparer.Ordinal);
        Assert.All(mine, f => Assert.True(string.CompareOrdinal(f, earlier) > 0, $"{f} sorts before {earlier}"));
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
