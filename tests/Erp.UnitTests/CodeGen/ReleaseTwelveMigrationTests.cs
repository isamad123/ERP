using Erp.CodeGen;
using Erp.CodeGen.Emit;

namespace Erp.UnitTests.CodeGen;

/// <summary>Release 1.2 migrations sort after every 1.0 and 1.1 file (CR-197 R-1890, the rule S1.81a uses).</summary>
public sealed class ReleaseTwelveMigrationTests
{
    [Fact]
    public void S181a_CR199_the_field_journey_files_carry_the_release_1_2_date_and_sort_after_every_earlier_release()
    {
        var files = Generator.Generate(Root()).Files.Keys.Where(f => f.EndsWith(".sql", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)).ToList();
        var mine = files.Where(f => f.Contains("s1_81a", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, mine.Count);
        Assert.All(mine, f => Assert.StartsWith("V20261224", f, StringComparison.Ordinal));
        var earlier = files.Where(f => !f.StartsWith("V20261224", StringComparison.Ordinal)).Max(StringComparer.Ordinal);
        Assert.All(mine, f => Assert.True(string.CompareOrdinal(f, earlier) > 0, $"{f} sorts before {earlier}"));

        var settings = Erp.CodeGen.Design.Settings.Load(Path.Combine(Root(), "tools", "Erp.CodeGen", "codegen-settings.yaml"));
        Assert.Equal("20261212", SqlEmitter.DateOf(settings, "S1.78d"));
        Assert.Equal("20261224", SqlEmitter.DateOf(settings, "S1.81a"));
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
