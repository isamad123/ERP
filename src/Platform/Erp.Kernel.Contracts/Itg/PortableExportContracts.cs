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

    /// <summary>What the customer said about the copy when they left (slice G19).</summary>
    public const string Received = "itg.portable_export.received";
    public const string Declined = "itg.portable_export.declined";
}

public sealed record PortableExportPartView(int Number, string Name, long Size, string Sha256);

/// <summary>
/// What a finished copy does not hold, by area and reason (S1.74d3, review H1; additive): <paramref name="Area"/> is a schema of the kernel (<c>iam</c>) or a part of a module's data design (<c>hrm.pay</c>),
/// <paramref name="Reason"/> the manifest's (<c>not_readable_by_requester</c>: the person who asked holds no right to read it), <paramref name="Whole"/> says that nothing of the area is in the copy.
/// </summary>
public sealed record PortableExportLeftOut(string Area, string Reason, int Tables, int Columns, bool Whole);

/// <summary>The part of the data design each table of a module comes from (generated), so that a copy names areas and not hundreds of tables.</summary>
public sealed record PortableExportAreas(IReadOnlyDictionary<string, string> Tables);

/// <summary>A copy that waits for a second person, at the copy's own address, which is open when the licence is locked (S1.74d3, review H2).</summary>
public sealed record PortableExportWaiting(Guid RequestId, string? RequestedByName, string? Reason, DateTimeOffset RequestedAt, bool Mine, bool CanApprove, string? ApproveProblem);

public sealed record PortableExportView(Guid Id, string Status, Guid RequestedBy, Guid ApprovedBy, string Reason, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, DateTimeOffset? ExpiresAt,
    string? ManifestSha256, string? ErrorKey, IReadOnlyList<PortableExportPartView> Parts)
{
    public IReadOnlyList<PortableExportLeftOut> LeftOut { get; init; } = [];

    /// <summary>The attached files of a finished copy; null for a copy made before files were part of it (slice G19, R-3370; additive).</summary>
    public PortableExportFiles? Files { get; init; }
}

/// <summary>What a copy holds of the attached files: how many, how large, how many the store could not give any more, and which kinds of record stayed out and why.</summary>
public sealed record PortableExportFiles(int Count, long Bytes, int Lost, IReadOnlyList<PortableExportFilesLeftOut> LeftOut);

/// <summary>Files of one kind of record that are not in the copy; <paramref name="Whole"/> is false when only some of them are missing.</summary>
public sealed record PortableExportFilesLeftOut(string OwnerType, string Reason, bool Whole);

/// <summary>The answer to a request: it waits for a second person as this held request.</summary>
public sealed record PortableExportRequested(Guid RequestId);

public sealed record PortableExportFile(byte[] Content, string FileName);

public interface IPortableExportService
{
    Task<PortableExportRequested> RequestAsync(string? reason, CancellationToken cancellationToken);

    /// <summary>404 unless the held request is a portable export one and the caller holds the export permission for all companies.</summary>
    Task RequireRequestAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>403 unless the caller holds the export permission for all companies.</summary>
    Task RequireReaderAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<PortableExportView>> ListAsync(CancellationToken cancellationToken);

    Task<PortableExportView> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The requester starts an approved export; the job then runs with their rights (R-1604).</summary>
    Task<PortableExportView> StartAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One zip part; only the person who asked may download it.</summary>
    Task<PortableExportFile> DownloadAsync(Guid id, int part, CancellationToken cancellationToken);
}

/// <summary>
/// The closing of this customer as their own administrators see it on the page of the copy (slice G19, R-3374). <paramref name="NotBefore"/>: nothing is deleted before this day;
/// <paramref name="State"/>: what was said about the copy (<c>received</c>, <c>declined</c>, null while nothing was said) and by whom; <paramref name="Receivable"/>: the copies made after the closing of which every file was
/// downloaded, which can be stated as received; <paramref name="CanState"/> is false once the deletion began.
/// </summary>
public sealed record PortableClosing(bool Closed, DateTimeOffset? ClosedAt, DateOnly? NotBefore, string? State, string? StatedBy, DateTimeOffset? StatedAt, IReadOnlyList<Guid> Receivable, bool CanState)
{
    public static readonly PortableClosing Open = new(false, null, null, null, null, null, [], false);
}

/// <summary>What the customer says about the copy of all data when they leave (slice G19, R-3374): without it, or the vendor's own record of it, their data is never deleted.</summary>
public interface ICustomerClosing
{
    Task<PortableClosing> GetAsync(CancellationToken cancellationToken);

    /// <summary>"We have received this copy": <paramref name="leftOutRead"/> is the tick that the person read what the copy does not hold.</summary>
    Task<PortableClosing> ReceivedAsync(Guid exportId, bool leftOutRead, CancellationToken cancellationToken);

    /// <summary>"We do not want a copy", with the reason in words.</summary>
    Task<PortableClosing> DeclinedAsync(string? reason, CancellationToken cancellationToken);
}

public sealed class PortableExportException(string errorKey, int status) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;

    public int Status { get; } = status;
}
