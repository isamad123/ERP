using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>Permission of the portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518): asking, approving, listing and downloading.</summary>
public static class PortableExportPermissions
{
    public const string Manage = "itg.portable_exports.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Manage, "itg", "permissions.itg.portable_exports.manage", IsSensitive: true),
    ];
}

/// <summary>Codes of the portable export.</summary>
public static class PortableExportCodes
{
    public const string HeldKind = "itg.portable_export";
    public const string Job = "kernel.portable_export";
    public const string Table = "itg.portable_exports";

    /// <summary>The owner type of the zip parts in <c>doc.files</c>.</summary>
    public const string OwnerType = "itg.portable_exports";

    public const string Requested = "itg.portable_export.requested";
    public const string Downloaded = "itg.portable_export.downloaded";

    public const string Completed = "itg.portable_export.completed";
}

public sealed record PortableExportPartView(int Number, string Name, long Size, string Sha256);

public sealed record PortableExportView(Guid Id, string Status, Guid RequestedBy, Guid ApprovedBy, string Reason, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, DateTimeOffset? ExpiresAt,
    string? ManifestSha256, string? ErrorKey, IReadOnlyList<PortableExportPartView> Parts);

/// <summary>The answer to a request: it waits for a second person as this held request.</summary>
public sealed record PortableExportRequested(Guid RequestId);

public sealed record PortableExportFile(byte[] Content, string FileName);

public interface IPortableExportService
{
    Task<PortableExportRequested> RequestAsync(string? reason, CancellationToken cancellationToken);

    /// <summary>404 unless the held request is a portable export one and the caller holds the export permission for all companies.</summary>
    Task RequireRequestAsync(Guid requestId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableExportView>> ListAsync(CancellationToken cancellationToken);

    Task<PortableExportView> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The requester starts an approved export; the job then runs with their rights (R-1604).</summary>
    Task<PortableExportView> StartAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One zip part; only the person who asked may download it.</summary>
    Task<PortableExportFile> DownloadAsync(Guid id, int part, CancellationToken cancellationToken);
}

public sealed class PortableExportException(string errorKey, int status) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;

    public int Status { get; } = status;
}
