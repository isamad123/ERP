using System.Security.Cryptography;
using System.Text;

namespace Erp.Kernel.Infrastructure.ControlPlane.Migration;

/// <summary>
/// The migration files of one module, as a set (slice S1.63a, review H1): the highest version for display, how many files, and the SHA-256 of their sorted
/// names. File names sort by slice and part, not by time (<c>SqlEmitter</c>), so a later release can add a file whose name is below the highest one already
/// applied; "pending" therefore compares the sets, never the highest name.
/// </summary>
public sealed record ModuleFiles(string Version, int Count, string Digest)
{
    /// <summary>Per module, the files of these scripts.</summary>
    public static IReadOnlyDictionary<string, ModuleFiles> Of(IEnumerable<MigrationScript> scripts)
    {
        ArgumentNullException.ThrowIfNull(scripts);
        return Of(scripts.Select(s => (s.Module, s.Name, s.Version)));
    }

    /// <summary>Per module, the files named (module, file name, version), for example the rows of a database's <c>meta.schema_history</c>.</summary>
    public static IReadOnlyDictionary<string, ModuleFiles> Of(IEnumerable<(string Module, string Name, string Version)> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return files.GroupBy(f => f.Module, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            var names = g.Select(f => f.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', names))));
            return new ModuleFiles(g.Select(f => f.Version).Max(StringComparer.Ordinal)!, names.Count, digest);
        }, StringComparer.Ordinal);
    }

    /// <summary>
    /// True when a database that recorded <paramref name="installedCount"/> files with <paramref name="installedDigest"/> has not run every file of
    /// <paramref name="release"/>: nothing recorded yet (versions recorded before this rule) is pending; a different set is pending unless the database ran
    /// more files than the release has (a newer release's database seen from an older host).
    /// </summary>
    public static bool Pending(ModuleFiles release, int? installedCount, string? installedDigest)
    {
        ArgumentNullException.ThrowIfNull(release);
        return installedDigest is null || installedCount is null
            || (!string.Equals(installedDigest, release.Digest, StringComparison.Ordinal) && installedCount.Value <= release.Count);
    }

    /// <summary>
    /// The same rule in SQL over <c>cp.tenant_module_versions m</c> of the database <c>d</c>, the release given as three parallel array parameters (modules,
    /// counts, digests): true when an installed module of the release is pending, or the database recorded no module at all.
    /// </summary>
    internal static string PendingSql(string modules, string counts, string digests) => $"""
        (not exists (select 1 from cp.tenant_module_versions m0 where m0.tenant_database_id = d.id)
         or exists (select 1 from cp.tenant_module_versions m join unnest({modules}::text[], {counts}::int[], {digests}::text[]) as rel(module, files, digest) on rel.module = m.module_id
                    where m.tenant_database_id = d.id
                      and (m.files_digest is null or m.files_count is null or (m.files_digest <> rel.digest and m.files_count <= rel.files))))
        """;
}
