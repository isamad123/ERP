using Erp.Kernel.Contracts.Packs;

namespace Erp.Kernel.Infrastructure.Packs;

/// <summary>What <c>pack validate</c> found: the pack's identity and counts, what stops a release (<see cref="Problems"/>) and what a reviewer should look at (<see cref="Warnings"/>).</summary>
public sealed record PackValidationReport(string? PackId, string? Version, int Objects, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Vendor-side authoring checks (S1.74b, FR-KRN-CFG-07, R-1516). <see cref="ValidateFolder"/> builds a pack source folder exactly as <c>pack build</c> does (every object
/// checked by its module's handler, hashes, safe file names, no statutory type) but into a scratch copy, so the source folder is never written; it then reports what a
/// reviewer should see before a release: release notes without an Urdu text and objects with no validation record. Nothing is signed or published here.
/// </summary>
public static class PackAuthoring
{
    public static PackValidationReport ValidateFolder(string folder, IReadOnlyCollection<IPackObjectHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        var problems = new List<string>();
        var warnings = new List<string>();
        if (!Directory.Exists(folder) || !File.Exists(Path.Combine(folder, PackArchive.SourceHeaderFile)))
        {
            return new PackValidationReport(null, null, 0, [$"{folder}: not a pack source folder (no {PackArchive.SourceHeaderFile})."], []);
        }

        var scratch = Path.Combine(Path.GetTempPath(), "erp-pack-validate-" + Guid.NewGuid().ToString("N"));
        try
        {
            Copy(folder, scratch);
            var (manifest, pack) = PackArchive.Build(scratch, handlers);
            var opened = PackArchive.Open(pack);
            if (manifest.ReleaseNotes.GetValueOrDefault("en") is not { Length: > 0 })
            {
                problems.Add("The release notes have no English text.");
            }

            if (manifest.ReleaseNotes.GetValueOrDefault("ur") is not { Length: > 0 })
            {
                warnings.Add("The release notes have no Urdu text (the i18n gate expects both).");
            }

            var unvalidated = manifest.Objects.Count(o => opened.FileOf(o).Validation is null);
            if (unvalidated > 0)
            {
                warnings.Add($"{unvalidated} of {manifest.Objects.Count} objects carry no validation record (reviewer, qualification, date, source).");
            }

            return new PackValidationReport(manifest.Id, manifest.Version, manifest.Objects.Count, problems, warnings);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException or IOException)
        {
            problems.Add(ex.Message);
            return new PackValidationReport(null, null, 0, problems, warnings);
        }
        finally
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static void Copy(string from, string to)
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
