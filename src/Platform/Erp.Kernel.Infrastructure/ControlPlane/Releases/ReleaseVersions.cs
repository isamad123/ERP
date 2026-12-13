using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Releases;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Releases;

/// <summary>
/// Where this host's release lives (slice S1.63a, R-679): the migrations it ships (<c>Migrations:Root</c>), the release folder that holds the signed
/// <c>release-manifest.json</c> and <c>VERSION</c> (the parent of the host's own folder in an installed archive; none for a build from source) and the version.
/// </summary>
public sealed record ReleaseInstallation(string? MigrationsRoot, string? ReleaseFolder, string ReleaseVersion)
{
    /// <summary>The installation of the running host: the archive layout of <c>build/release/package.sh</c> (hosts in sub-folders of the release folder).</summary>
    public static ReleaseInstallation Detect(string? migrationsRoot)
    {
        var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName;
        var folder = parent is not null && File.Exists(Path.Combine(parent, ReleaseManifest.FileName)) ? parent : null;
        var version = folder is not null && File.Exists(Path.Combine(folder, "VERSION")) ? File.ReadAllText(Path.Combine(folder, "VERSION")).Trim() : null;
        version ??= typeof(ReleaseInstallation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        return new ReleaseInstallation(migrationsRoot, folder, version);
    }
}

/// <summary>The on-premise pre-check, kept for ten minutes: hashing every file of a release is not done on each page load.</summary>
public sealed class ReleaseCheckCache : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ReleaseCheck? _last;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal async Task<ReleaseCheck> GetAsync(DateTimeOffset now, Func<Task<ReleaseCheck>> check)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_last is { CheckedAt: { } at } && now - at < Lifetime)
            {
                return _last;
            }

            _last = await check().ConfigureAwait(false);
            return _last;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

/// <summary>
/// The customer's version page (FR-ADM-OPS-09; slice S1.63a Build item 5, R-679). Installed module versions come from the control plane
/// (<c>cp.tenant_module_versions</c> of the request's own database), shipped ones from the release's migrations; a module whose shipped version is newer
/// waits for the provider's (or the on-premise operator's) migration run. The change log is the release catalogue shipped with the build, each release marked
/// covered when it came out on or before the licence's maintenance end. An installation from the release archive (one with a signed manifest; the same
/// build serves SaaS and on premises, NFR-20) is checked against that manifest, read only, as <c>release verify</c> does (the vendor's public key from <c>cp.signing_keys</c>, purpose <c>update</c>). Nothing is ever installed here.
/// </summary>
public sealed class ReleaseVersions(ControlPlaneOptions controlPlane, TenantContext tenant, ILicenceService licence, ReleaseInstallation installation, ReleaseCheckCache cache, IClock clock)
    : IReleaseVersions
{
    private sealed record CatalogueEntry(string Version, DateOnly ReleasedOn, string NotesKey);

    private static readonly Lazy<IReadOnlyList<CatalogueEntry>> Catalogue = new(ReadCatalogue);

    public async Task<VersionView> VersionAsync(CancellationToken cancellationToken)
    {
        var view = await licence.LicenceAsync(cancellationToken).ConfigureAwait(false);
        var modules = tenant.InstalledModules.Append(MigrationSet.Kernel).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var shipped = Shipped(modules);
        var installed = new Dictionary<string, (string Version, DateTimeOffset At, int? Files, string? Digest)>(StringComparer.Ordinal);
        await using (var c = new NpgsqlConnection(controlPlane.ConnectionString))
        {
            await c.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Sql.Command(c, null, "select module_id, installed_version, installed_at, files_count, files_digest from cp.tenant_module_versions where tenant_database_id = $1", [tenant.Tenant.TenantDatabaseId]);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                installed[reader.GetString(0)] = (reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4));
            }
        }

        var rows = modules.Select(m =>
        {
            var has = installed.TryGetValue(m, out var i);
            var ship = shipped.GetValueOrDefault(m);
            // Review H1: the set of files decides, never the highest name (names sort by slice, not by time).
            return new ModuleVersion(m, has ? i.Version : null, has ? i.At : null, ship?.Version, ship is not null && (!has || ModuleFiles.Pending(ship, i.Files, i.Digest)));
        }).ToList();
        var maintenance = view.MaintenanceExpiresAt;
        var log = Catalogue.Value.Where(e => !IsNewer(e.Version, installation.ReleaseVersion))
            .Select(e => new ReleaseNote(e.Version, e.ReleasedOn, e.NotesKey, maintenance is null || e.ReleasedOn <= maintenance.Value))
            .Reverse().ToList();
        var check = installation.ReleaseFolder is not null
            ? await cache.GetAsync(clock.UtcNow, () => CheckFolderAsync(controlPlane.ConnectionString, installation.ReleaseFolder, clock.UtcNow, cancellationToken)).ConfigureAwait(false)
            : new ReleaseCheck(false, null, null, 0, [], null);
        return new VersionView(installation.ReleaseVersion, rows, rows.Any(r => r.UpdatePending), maintenance, log, check);
    }

    private IReadOnlyDictionary<string, ModuleFiles> Shipped(IReadOnlyList<string> modules)
    {
        if (installation.MigrationsRoot is not { Length: > 0 } root || !Directory.Exists(root))
        {
            return new Dictionary<string, ModuleFiles>(StringComparer.Ordinal);
        }

        var set = MigrationSet.FromRoot(root);
        try
        {
            return ModuleFiles.Of(set.TenantScripts(modules.Where(set.Modules.Contains)));
        }
        catch (DirectoryNotFoundException)
        {
            return new Dictionary<string, ModuleFiles>(StringComparer.Ordinal);
        }
    }

    /// <summary><c>release verify</c>, read only: the signature (when the manifest carries one) against the vendor's update keys of the control plane, then every file.</summary>
    internal static async Task<ReleaseCheck> CheckFolderAsync(string controlPlaneConnection, string folder, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var release = SignedRelease.Parse(await File.ReadAllTextAsync(Path.Combine(folder, ReleaseManifest.FileName), cancellationToken).ConfigureAwait(false));
        bool? signature = null;
        if (release.IsSigned)
        {
            await using var c = new NpgsqlConnection(controlPlaneConnection);
            await c.OpenAsync(cancellationToken).ConfigureAwait(false);
            var key = await Sql.ScalarAsync<byte[]>(c, null, "select public_key from cp.signing_keys where key_id = $1 and purpose = 'update' and revoked_at is null", cancellationToken, release.KeyId).ConfigureAwait(false);
            signature = key is not null && release.Verify(PemEncoding.WriteString("PUBLIC KEY", key));
        }

        // Review M5: the package writes the manifest unsigned on purpose (S1.53b; the archive's SHA256SUMS is signed and checked before unpacking), so an
        // unsigned manifest is not a problem: the page says so in a neutral note (SignatureValid null). A signature that is there must verify.
        var problems = release.Manifest.Check(folder).Take(20).ToList();
        if (signature is false)
        {
            problems.Insert(0, "signature");
        }

        return new ReleaseCheck(true, release.Manifest.Version, signature, release.Manifest.Files.Count, problems, now);
    }

    /// <summary>True when <paramref name="version"/> is a later release than <paramref name="running"/> (versions compared as numbers; text otherwise).</summary>
    internal static bool IsNewer(string version, string running) =>
        Version.TryParse(version, out var a) && Version.TryParse(running, out var b) ? a > b : string.CompareOrdinal(version, running) > 0;

    private static IReadOnlyList<CatalogueEntry> ReadCatalogue()
    {
        using var stream = typeof(ReleaseVersions).Assembly.GetManifestResourceStream("Erp.Kernel.Infrastructure.ControlPlane.Releases.release-catalogue.json")
            ?? throw new InvalidOperationException("The release catalogue is not embedded.");
        var json = JsonNode.Parse(stream)!["releases"]!.AsArray();
        return [.. json.Select(r => new CatalogueEntry(r!["version"]!.GetValue<string>(), DateOnly.ParseExact(r["releasedOn"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture), r["notesKey"]!.GetValue<string>()))];
    }
}
