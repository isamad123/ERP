using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Documents;

/// <summary>
/// Permissions of the file mechanism (slice S1.11c1; KRN-DOC-01 to KRN-DOC-04). Files follow their record (ruling Q23): the
/// permissions to see, add, replace and delete a file are the owning record's own read and update permissions, registered
/// with the owner type. Only the two rights below belong to the files themselves.
/// </summary>
public static class DocumentPermissions
{
    /// <summary>Put a file under legal hold or release it (ruling Q24).</summary>
    public const string LegalHold = "doc.files.legal_hold";

    /// <summary>List files past their retention that wait for an administrator's review (ruling Q24).</summary>
    public const string RetentionReview = "doc.files.retention_review";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(LegalHold, "doc", "permissions.doc.files.legal_hold", true),
        new(RetentionReview, "doc", "permissions.doc.files.retention_review", false),
    ];
}

/// <summary>Status values of <c>doc.files</c> (the data design lists them).</summary>
public static class FileStatuses
{
    public const string Uploading = "uploading";
    public const string Clean = "clean";
    public const string Infected = "infected";
    public const string Quarantined = "quarantined";
    public const string Deleted = "deleted";

    /// <summary>The <c>storage_key</c> of a file whose content retention destroyed (the row itself is kept).</summary>
    public const string PurgedKey = "purged";
}

/// <summary>Error titles of the file mechanism (localization keys, <c>Documents/Localization/documents.*.json</c>).</summary>
public static class DocumentErrors
{
    public const string Invalid = "errors.document.invalid";
    public const string NotFound = "errors.document.not_found";
    public const string Forbidden = "errors.access.forbidden";
    public const string UnknownOwner = "errors.document.owner_unknown";
    public const string TooLarge = "errors.document.too_large";
    public const string TypeNotAllowed = "errors.document.type_not_allowed";
    public const string Empty = "errors.document.empty";
    public const string NotReady = "errors.document.not_ready";
    public const string StorageFull = "errors.document.storage_full";
    public const string Held = "errors.document.legal_hold";
    public const string HeldByProduct = "errors.document.held_by_product";
}

/// <summary>Events and security events of the file mechanism.</summary>
public static class DocumentEvents
{
    /// <summary>Outbox event: a document is about to expire (reminder to the uploader).</summary>
    public const string Expiring = "kernel.document.expiring";

    /// <summary>Security event: a scan found a virus.</summary>
    public const string Infected = "doc.file_infected";

    public const string LegalHoldSet = "doc.legal_hold_set";
    public const string LegalHoldReleased = "doc.legal_hold_released";
}

/// <summary>One stored file (a version of an attachment) as the API shows it.</summary>
public sealed record AttachmentInfo(
    Guid Id,
    string OwnerType,
    Guid OwnerId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Checksum,
    int VersionNo,
    Guid? PreviousFileId,
    string Status,
    string? DocumentType,
    DateOnly? ExpiresOn,
    bool IsSensitive,
    bool LegalHold,
    string? LegalHoldReason,
    bool Scanned,
    DateTimeOffset UploadedAt,
    Guid UploadedBy);

/// <summary>A file to store. <paramref name="ReplacesFileId"/> makes it the next version of that attachment.</summary>
public sealed record AttachmentUpload(
    string OwnerType,
    Guid OwnerId,
    string FileName,
    byte[] Content,
    string? DocumentType,
    DateOnly? ExpiresOn,
    bool IsSensitive,
    Guid? ReplacesFileId);

/// <summary>Content and name of a download.</summary>
public sealed record AttachmentContent(string FileName, string ContentType, byte[] Content);

/// <summary>A file past its retention that an administrator reviews.</summary>
/// <param name="FileId">The file.</param>
/// <param name="OwnerType">The kind of record it belongs to.</param>
/// <param name="OwnerId">The record.</param>
/// <param name="FileName">Its name.</param>
/// <param name="DocumentType">Its type.</param>
/// <param name="DueOn">The day its time was over.</param>
/// <param name="RuleOlder">The rule archives or destroys, but was saved before this file had a type (G9, R-3309; additive): it is listed instead, until somebody saves the rule again.</param>
public sealed record RetentionReviewItem(Guid FileId, string OwnerType, Guid OwnerId, string FileName, string DocumentType, DateOnly DueOn, bool RuleOlder = false);

/// <summary>A file somebody put under legal hold by hand, with the words given (S1.97, R-2947): what a person may release again.</summary>
public sealed record LegalHoldItem(Guid FileId, string OwnerType, Guid OwnerId, string FileName, string? DocumentType, string Reason);

/// <summary>A file that can be put under legal hold (S1.97, R-3089).</summary>
public sealed record HoldableFile(Guid FileId, string OwnerType, Guid OwnerId, string FileName, string? DocumentType);

/// <summary>
/// A file the virus scan stopped (G26, B115, R-3924; FR-KRN-DOC-02). What it is called is told to whoever may read its record, and to the person who sent it; everybody else learns the kind of record and the time.
/// </summary>
/// <param name="FileId">The file; nobody opens it.</param>
/// <param name="OwnerType">The kind of record; null for a kind its module keeps from everybody but its own readers.</param>
/// <param name="FileName">Null where the caller may not know it.</param>
/// <param name="DocumentType">As the name.</param>
/// <param name="SentAt">When it was sent.</param>
/// <param name="FoundAt">When the scan stopped it.</param>
/// <param name="SentBy">Who sent it: for whoever knows the name, and for an administrator whose right on users covers that person while the paper is an ordinary one.</param>
/// <param name="Mine">The caller sent it.</param>
public sealed record BlockedFile(Guid FileId, string? OwnerType, string? FileName, string? DocumentType, DateTimeOffset SentAt, DateTimeOffset? FoundAt, string? SentBy, bool Mine);

/// <summary>The newest blocked files; <paramref name="More"/> says that older ones are left out.</summary>
public sealed record BlockedFiles(IReadOnlyList<BlockedFile> Files, bool More);

/// <summary>What the search for a file to hold found, newest first; <paramref name="More"/> says that a longer text would find less.</summary>
public sealed record HoldableFiles(IReadOnlyList<HoldableFile> Files, bool More);

/// <summary>
/// What the signed-in person may do with the files of one record (ruling Q23): read it and its files, change them, and read
/// files of a sensitive kind. The owner (a module, or the kernel for workflow tasks) decides, including data scopes.
/// </summary>
public sealed record AttachmentOwnerAccess(Guid CompanyId, bool CanRead, bool CanWrite, bool CanReadSensitive);

/// <summary>
/// A kind of record that can carry files (KRN-DOC-01). Modules register theirs with the kernel (a module through this contract: CR-114 moved it here from the kernel application layer); the owner type is the table
/// name (for example <c>wf.workflow_tasks</c>). Returns null when the record does not exist.
/// </summary>
public interface IAttachmentOwner
{
    string OwnerType { get; }

    Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>
/// An attachment owner whose photographs must not keep the metadata a camera writes into them (slice S1.67a, CR-151; FR-HRM-TFA-64): before a JPEG or PNG of such an
/// owner is stored, the attachment service removes its EXIF, XMP and text metadata (a phone's camera writes the position there), so the place of a task event
/// lives only in the evidence the module keeps apart (DAT-03). The picture itself is unchanged.
/// </summary>
public interface IImageMetadataStrippingOwner
{
    /// <summary>True for an owner whose images lose their metadata at upload.</summary>
    bool StripsImageMetadata { get; }
}

/// <summary>
/// An attachment owner every file of which is sensitive whatever the uploader said (slice S1.67a, CR-151; FR-HRM-TFA-29, -46): the attachment service stores the file
/// with <c>is_sensitive</c> set, so every read of its content is written to the access log and needs the owner's sensitive read. A file stored before its owner became one is judged the same way
/// (S1.84b, R-2295). Additive.
/// </summary>
public interface ISensitiveFilesOwner
{
    /// <summary>True for an owner whose files are always stored as sensitive.</summary>
    bool FilesAreSensitive { get; }
}

/// <summary>
/// An attachment owner whose record says what kind of paper its files are (G9, CR-235, R-3309; FR-HRM-DOC-01, FR-KRN-DOC-04): a file is stored with that type whatever the uploader sent, so the rules of keeping reach it.
/// Additive.
/// </summary>
public interface ITypedFilesOwner
{
    /// <summary>The type of the record's files (a code a rule of keeping can name); null when the record says none.</summary>
    Task<string?> DocumentTypeAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>
/// An attachment owner whose files are a function a phone may need to be trusted for, or that asks for a step-up (review S1.61a M1: a payslip PDF downloaded
/// through the general file routes is a payslip view). The attachment service asks the kernel's device gate for <see cref="DeviceFunction"/> before it asks the
/// owner; a refusal is 403 with the gate's key. A browser session passes untouched.
/// </summary>
public interface IDeviceGatedAttachmentOwner
{
    string DeviceFunction { get; }

    /// <summary>Whether the files of this record are such a function (S1.76b, additive): an owner that says nothing means all of them; a letter means only one that states the salary.</summary>
    Task<bool> AsksAsync(Guid ownerId, CancellationToken cancellationToken) => Task.FromResult(true);
}

/// <summary>
/// An attachment owner whose records hold papers of two sides (G14 review, R-3756): a file is deleted, restored to an earlier version or replaced by a new one only by the person who added
/// every version of it, so one side never removes the other's paper. Additive.
/// </summary>
public interface IOwnFileChangesOwner
{
}

/// <summary>
/// The current files of a record (CR-114, first used by slice S1.32b): the ids of its attachments that are not deleted, archived, infected or
/// quarantined (clean, or still waiting for the scan), newest first. For a module that keeps the file ids on its own document (the leave
/// request's <c>file_ids</c>, FR-HRM-LVE-16). No access check: the caller has its own. Read on the caller's transaction when given.
/// </summary>
public interface IRecordFiles
{
    Task<IReadOnlyList<Guid>> CurrentAsync(string ownerType, Guid ownerId, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// The same files with what a module checks before it relies on one (CR-122, first used by the HR document vault): name, kind, size, whether it is marked
    /// sensitive (its downloads are in the access log) and its scan status. Newest first, infected and quarantined files included so a module can say why a file
    /// is unusable. No access check: the caller has its own.
    /// </summary>
    Task<IReadOnlyList<RecordFileInfo>> CurrentDetailsAsync(string ownerType, Guid ownerId, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>Whether the record holds a file, not deleted, that somebody other than <paramref name="userId"/> added (G14 review, R-3755, additive). No access check: the caller has its own.</summary>
    Task<bool> AddedByOthersAsync(string ownerType, Guid ownerId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// The SHA-256 checksum (as stored, lower-case hex) of each named file that is still current (clean or waiting for the scan; not deleted or archived), for a
    /// module that compares files without reading them (the duplicate receipt check of expense claims, slice S1.42, CR-098 detail c). Files not found are left
    /// out. No access check: the caller has its own.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> ChecksumsAsync(IReadOnlyCollection<Guid> fileIds, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Puts every version of each named file on legal hold with the reason given, on the caller's transaction (slice S1.36b, review finding 3, CR-109 S1.36b
    /// detail n): for a module whose decided record relies on a file, so the file can no longer be deleted (a newer version may still be added; it inherits the hold
    /// and the older version the record names stays). A hold a person set stays beside it, each with its own reason and released by itself (S1.97); a version the product holds already keeps that reason. Each change is in the change log and the security events like
    /// a hold set by hand, with the acting user. The reason starts with the owner type and <c>:</c> or <c>/</c> (<c>hrm.cases:…</c>, <c>hrm.tasks/…</c>): that tells it from a hold a person
    /// set, so the list of holds leaves it out and nobody releases it by hand (S1.97, R-2947, R-3094); the module releases its own (<see cref="ReleaseHoldAsync"/>). No access check: the caller has its own.
    /// </summary>
    Task HoldAsync(IReadOnlyCollection<Guid> fileIds, string reason, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Releases the hold a module set itself (S1.67b, CR-154, R-1056; additive): only versions of the named files whose hold reason starts with <paramref name="reasonPrefix"/> (the
    /// reason the module gave to <see cref="HoldAsync"/>), so a hold a person set by hand, with another reason, is never touched. For a module whose retention period for a
    /// decided record has ended: it releases its own protection, then destroys the files through the privacy file contract, which still honours every remaining legal hold.
    /// Each change is in the change log and the security events like a release by hand, with the acting user. No access check: the caller has its own.
    /// </summary>
    Task ReleaseHoldAsync(IReadOnlyCollection<Guid> fileIds, string reasonPrefix, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Records of a kind that have files without a type, after <paramref name="after"/> in the order of their ids (G9, R-3309; additive): files kept before their owner said what they are (<see cref="ITypedFilesOwner"/>).
    /// </summary>
    Task<IReadOnlyList<Guid>> UntypedAsync(string ownerType, Guid? after, int most, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Gives the files of each record that have no type the one named, each with its entry in the change log, and answers how many. A rule of keeping saved before now does not archive or destroy these files by itself:
    /// they are listed for review until somebody saves the rule again.
    /// </summary>
    Task<int> GiveTypesAsync(string ownerType, IReadOnlyDictionary<Guid, string> types, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>One current file of a record as <see cref="IRecordFiles.CurrentDetailsAsync"/> answers (status as in <see cref="FileStatuses"/>).</summary>
public sealed record RecordFileInfo(Guid Id, string FileName, string ContentType, long SizeBytes, bool IsSensitive, string Status, DateTimeOffset UploadedAt)
{
    /// <summary>The kind the uploader gave the file (<c>documentType</c>), when any (S1.67a, CR-151: a task tells reference documents from evidence by it).</summary>
    public string? DocumentType { get; init; }

    /// <summary>The user who uploaded the file (S1.67a, CR-151: only an assignee's evidence counts for a submission).</summary>
    public Guid UploadedBy { get; init; }
}

/// <summary>
/// What a module may ask of the file mechanism to store a file it already holds (slice S1.24c, CR-080 detail; used by the HR policy publications, whose file is part of the
/// record from the start): the same checks as the attachment API (kind, size, scan, encryption, versions, retention) and the owner's own access rules. Additive; implemented by the attachment service.
/// </summary>
public interface IAttachmentUploader
{
    Task<AttachmentInfo> UploadAsync(AttachmentUpload upload, CancellationToken cancellationToken);
}

/// <summary>
/// What a module may ask of the file mechanism to read the content of a file it holds (slice S1.40b, CR-094 S1.40b detail; used by the HR payslips to make the password-protected copy):
/// the same checks as the attachment download (the owning record's access rules, the scan state, the checksum) and the access log of a sensitive file. Additive; implemented by the attachment service.
/// </summary>
public interface IAttachmentReader
{
    Task<AttachmentContent> ReadAsync(Guid fileId, CancellationToken cancellationToken);
}

/// <summary>A refusal of <see cref="IAttachmentUploader"/>: a localization key and the HTTP status the attachment API answers it with.</summary>
public sealed class AttachmentUploadException(string errorKey, int status = 400) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;

    public int Status { get; } = status;
}
