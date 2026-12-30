using System.Text.Json.Nodes;

namespace Erp.Kernel.Contracts.Packs;

/// <summary>Object types in a pack and how many objects of each (the contents summary, FR-ADM-PKG-01).</summary>
public sealed record PackContentCount(string Type, int Count);

/// <summary>A newer published version of an installed pack (FR-ADM-PKG-01 "available updates with release notes").</summary>
public sealed record PackUpdateView(string Version, DateTimeOffset ReleasedAt, IReadOnlyDictionary<string, string> ReleaseNotes, bool Compatible, bool Licensed);

/// <summary>An installed pack as the pack manager shows it.</summary>
public sealed record InstalledPackView(
    string PackId,
    string Kind,
    string? Country,
    IReadOnlyDictionary<string, string> Title,
    string Version,
    string? PreviousVersion,
    DateTimeOffset InstalledAt,
    DateTimeOffset? UpgradedAt,
    string CompatibleFrom,
    string? CompatibleTo,
    bool Compatible,
    IReadOnlyDictionary<string, string> ReleaseNotes,
    IReadOnlyList<PackContentCount> Contents,
    int Overridden,
    int Conflicts,
    int Retired,
    IReadOnlyList<PackUpdateView> Updates);

/// <summary>A pack of the catalogue that is not installed (the wizard's pack step and the manager's "available").</summary>
public sealed record AvailablePackView(
    string PackId,
    string Kind,
    string? Country,
    IReadOnlyDictionary<string, string> Title,
    string Version,
    DateTimeOffset ReleasedAt,
    IReadOnlyDictionary<string, string> ReleaseNotes,
    bool Licensed,
    bool Compatible,
    IReadOnlyList<PackContentCount> Contents);

/// <summary>
/// An install, an upgrade or the settling of one object that waits for a second person. For an object (S1.74d3, additive): its type, key and company, and how it would be settled (<c>keep</c>, <c>take_pack</c>,
/// <c>merge</c>); <paramref name="Outdated"/>: the pack offers another value since, so this request can only be refused and the object can be settled anew.
/// </summary>
public sealed record PendingPackChange(Guid RequestId, string Action, string PackId, string? Version, Guid? ItemId, DateTimeOffset RequestedAt, bool Mine, string? Type = null, string? Key = null,
    Guid? CompanyId = null, string? Resolution = null, bool Outdated = false);

/// <summary>The pack manager (FR-ADM-PKG-01): installed packs, packs available to install, and changes waiting for approval.</summary>
public sealed record PackManagerView(
    string ProductVersion,
    IReadOnlyList<InstalledPackView> Installed,
    IReadOnlyList<AvailablePackView> Available,
    IReadOnlyList<PendingPackChange> Pending,
    bool ApprovalRequired);

/// <summary>
/// One object of an installed pack with the pack's value and the customer's (the diff view, FR-HRM-POL-06): <see cref="Changed"/> is
/// worked out now (the customer's value no longer equals what the installer left); <see cref="ConflictVersion"/> and
/// <see cref="ConflictValue"/> are the pack's newer value that an upgrade did not apply.
/// </summary>
public sealed record PackItemView(
    Guid Id,
    string Type,
    string Key,
    Guid? CompanyId,
    string? CompanyCode,
    string Version,
    bool Changed,
    JsonObject? PackValue,
    JsonObject? CustomerValue,
    string? ConflictVersion,
    JsonObject? ConflictValue,
    string? RetiredIn,
    JsonObject? Validation = null);

/// <summary>The objects of one installed pack.</summary>
public sealed record PackItemsView(string PackId, string Version, int Total, bool Truncated, IReadOnlyList<PackItemView> Items);

/// <summary>Install or upgrade: the version (the latest compatible one when empty) and the reason shown to an approver.</summary>
/// <summary>
/// One object of a staged pack release as an install or upgrade would treat it (slice S1.46a Build item 3, CR-102; FR-HRM-CPL-04, GHR-08, FR-HRM-POL-06): <see cref="Effect"/> is
/// <c>add</c> (a new object), <c>update</c> (the pack's value replaces the unchanged one), <c>keep</c> (the customer changed the object: theirs stays and the pack's value is offered),
/// <c>unchanged</c>, <c>retire</c> (the pack no longer holds it) or <c>keep_retired</c> (the customer changed an object the pack no longer holds).
/// </summary>
public sealed record PackImpactItem(string Type, string Key, Guid? CompanyId, string? CompanyCode, string Effect, JsonObject? CustomerValue, JsonObject? PackValue)
{
    /// <summary>G24 (R-3857): what to look at in the pack's value, only where the pack would add or change the object.</summary>
    public IReadOnlyList<PackObjectWarning> Warnings { get; init; } = [];
}

/// <summary>The preview of a staged release: what an upgrade (or first install) would do, object by object, with nothing written.</summary>
public sealed record PackImpactView(string PackId, string? FromVersion, string ToVersion, IReadOnlyDictionary<string, int> Counts, int Total, bool Truncated, IReadOnlyList<PackImpactItem> Items)
{
    /// <summary>S1.54d (R-460): how many objects of the version carry no validation record, and whether <c>cfg.packs.require_validation</c> makes the change wait for a second person.</summary>
    public int Unvalidated { get; init; }

    public bool NeedsSecondApprover { get; init; }
}

public sealed record PackInstallRequest(string? PackId, string? Version, string? Reason);

/// <summary>"Take the pack value" of one object, with the reason shown to an approver.</summary>
public sealed record PackReasonRequest(string? Reason);

/// <summary>
/// S1.74b (FR-ADM-PKG-02, R-1517): how a conflicting pack object is settled: <c>keep</c> the customer's value, <c>take_pack</c> the pack's value or <c>merge</c>
/// (each top-level field of the object from <c>tenant</c> or <c>pack</c>, the customer's value where a field is not named). No value is invented.
/// </summary>
public sealed record PackResolveRequest(string Resolution, IReadOnlyDictionary<string, string>? Fields, string? Reason);

/// <summary>The answer of a pack action: an HTTP status, a refusal key and explanation, or the body (applied report or pending request).</summary>
public sealed record PackActionResult(int Status, object? Body = null, string? ErrorKey = null, string? Detail = null);

/// <summary>The pack manager's service (slice S1.23b Build items 10 and 11; contract "Pack manager API").</summary>
public interface IPackManager
{
    Task<PackManagerView> OverviewAsync(CancellationToken cancellationToken);

    /// <summary>The objects of an installed pack (null when it is not installed); <paramref name="changedOnly"/> keeps the changed ones and the conflicts.</summary>
    Task<PackItemsView?> ItemsAsync(string packId, bool changedOnly, CancellationToken cancellationToken);

    /// <summary>What installing or upgrading to <paramref name="version"/> (the latest when empty) would change, object by object, without writing anything (S1.46a, CR-102).</summary>
    Task<PackActionResult> ImpactAsync(string packId, string? version, string? objectType, CancellationToken cancellationToken);

    Task<PackActionResult> InstallAsync(PackInstallRequest request, CancellationToken cancellationToken);

    Task<PackActionResult> UpgradeAsync(string packId, PackInstallRequest request, CancellationToken cancellationToken);

    Task<PackActionResult> TakePackValueAsync(Guid itemId, PackReasonRequest request, CancellationToken cancellationToken);

    /// <summary>Settles one conflicting object: keep the customer's value, take the pack's or merge field by field; held for a second person while approval is on (S1.74b, FR-ADM-PKG-02).</summary>
    Task<PackActionResult> ResolveAsync(Guid itemId, PackResolveRequest request, CancellationToken cancellationToken);
}
