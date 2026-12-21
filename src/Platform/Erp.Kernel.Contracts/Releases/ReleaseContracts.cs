namespace Erp.Kernel.Contracts.Releases;

/// <summary>One module of the customer's database: the version installed (with when), the version this release ships, and whether an update waits.</summary>
public sealed record ModuleVersion(string Module, string? Installed, DateTimeOffset? InstalledAt, string? Shipped, bool UpdatePending);

/// <summary>A release of the change log: its version and date, the text key of its notes, and whether the customer's maintenance covers it.</summary>
public sealed record ReleaseNote(string Version, DateOnly ReleasedOn, string NotesKey, bool CoveredByMaintenance);

/// <summary>
/// The on-premise pre-check (slice S1.63a, R-679): the installation folder against its own signed <c>release-manifest.json</c>, as <c>release verify</c> does.
/// <c>Available</c> is false when the installation has no manifest (a SaaS host, or a build from source); problems are listed by file name only.
/// </summary>
public sealed record ReleaseCheck(bool Available, string? Version, bool? SignatureValid, int Files, IReadOnlyList<string> Problems, DateTimeOffset? CheckedAt);

/// <summary>The version page (FR-ADM-OPS-09): the release the hosts run, the modules, the maintenance end date, the change log and the pre-check.</summary>
public sealed record VersionView(string ReleaseVersion, IReadOnlyList<ModuleVersion> Modules, bool UpdatePending, DateOnly? MaintenanceExpiresAt, IReadOnlyList<ReleaseNote> ChangeLog, ReleaseCheck Check);

/// <summary>The customer's version page (slice S1.63a Build item 5). Read only: nothing is ever installed from here (no automatic updating).</summary>
public interface IReleaseVersions
{
    Task<VersionView> VersionAsync(CancellationToken cancellationToken);
}

/// <summary>The diagnostic bundle of an on-premises installation (S1.74b, FR-ADM-PLT-12, R-1514): a zip the customer sends to the vendor's support.</summary>
public sealed record DiagnosticsFile(string FileName, byte[] Content);

/// <summary>
/// Builds the diagnostic bundle: versions, licence state without a key or signature, health, job failures as counts per job, setting keys without values and the
/// environment. It holds no personal data, no setting value and no secret. On premises only; the file's own manifest lists each part with its SHA-256.
/// </summary>
public interface IDiagnosticsBundle
{
    Task<DiagnosticsFile> BuildAsync(CancellationToken cancellationToken);
}

/// <summary>The bundle is only for an installation the customer runs: a SaaS customer's support looks at the platform's own tools.</summary>
public sealed class DiagnosticsRefusedException(string errorKey) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}
