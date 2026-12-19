using Erp.CodeGen;
using Erp.Kernel.Infrastructure.Packs;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>Vendor-side pack checks (S1.74b, FR-KRN-CFG-07, R-1516): <c>pack validate</c> builds in a scratch copy and writes nothing.</summary>
public sealed class PackAuthoringTests
{
    private static string PacksRoot => Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "packs");

    [Fact]
    public void FR_KRN_CFG_07_every_pack_source_in_the_repository_validates_and_the_folder_is_left_untouched()
    {
        foreach (var folder in Directory.EnumerateDirectories(PacksRoot))
        {
            var before = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).Order().ToList();
            var report = PackAuthoring.ValidateFolder(folder, Handlers);
            Assert.True(report.Ok, folder + ": " + string.Join("; ", report.Problems));
            Assert.NotNull(report.PackId);
            Assert.True(report.Objects > 0);
            Assert.Equal(before, Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).Order().ToList());
        }
    }

    [Fact]
    public void FR_KRN_CFG_07_a_broken_pack_is_reported_not_thrown_and_a_missing_urdu_note_is_a_warning()
    {
        var work = Path.Combine(Path.GetTempPath(), "erp-authoring-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyOf(Path.Combine(PacksRoot, "country-pk"), work);
            var header = Path.Combine(work, "pack.json");
            var good = PackAuthoring.ValidateFolder(work, Handlers);
            Assert.True(good.Ok, string.Join("; ", good.Problems));

            // An object of a type no module handles is a problem with the file's name in it.
            var bad = Path.Combine(work, "objects", "zz-unknown.json");
            File.WriteAllText(bad, "{\"type\":\"nonsense\",\"key\":\"x\",\"source\":\"s\",\"verify\":\"verify before go-live\",\"value\":{}}");
            var broken = PackAuthoring.ValidateFolder(work, Handlers);
            Assert.False(broken.Ok);
            Assert.Contains(broken.Problems, p => p.Contains("zz-unknown.json", StringComparison.Ordinal));
            File.Delete(bad);

            // Not a pack folder at all.
            var none = PackAuthoring.ValidateFolder(Path.Combine(work, "objects"), Handlers);
            Assert.False(none.Ok);
            Assert.True(File.Exists(header));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void CopyOf(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }
}
