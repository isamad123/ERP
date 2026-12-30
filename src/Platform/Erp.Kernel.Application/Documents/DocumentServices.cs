using Erp.Kernel.Contracts.Documents;

namespace Erp.Kernel.Application.Documents;

/// <summary>Attachments of records: add, replace, list, download, versions, restore, delete and legal hold (KRN-DOC-01 to KRN-DOC-04).</summary>
public interface IAttachmentService
{
    Task<AttachmentInfo> UploadAsync(AttachmentUpload upload, CancellationToken cancellationToken);

    /// <summary>The current (latest, not deleted, not archived) files of a record.</summary>
    Task<IReadOnlyList<AttachmentInfo>> ListAsync(string ownerType, Guid ownerId, CancellationToken cancellationToken);

    Task<AttachmentInfo?> GetAsync(Guid fileId, CancellationToken cancellationToken);

    /// <summary>The versions of the attachment the file belongs to, newest first.</summary>
    Task<IReadOnlyList<AttachmentInfo>> VersionsAsync(Guid fileId, CancellationToken cancellationToken);

    Task<AttachmentContent> DownloadAsync(Guid fileId, CancellationToken cancellationToken);

    /// <summary>Makes an earlier version the current one again, as a new version.</summary>
    Task<AttachmentInfo> RestoreAsync(Guid fileId, CancellationToken cancellationToken);

    /// <summary>Hides the attachment (every version); the content stays until retention removes it.</summary>
    Task DeleteAsync(Guid fileId, CancellationToken cancellationToken);

    Task SetLegalHoldAsync(Guid fileId, bool hold, string? reason, CancellationToken cancellationToken);

    Task<IReadOnlyList<RetentionReviewItem>> RetentionReviewAsync(CancellationToken cancellationToken);

    /// <summary>The files under a legal hold a person set by hand, of the companies the caller's legal-hold right covers (S1.97, R-2947). A hold a module set for its own record is never listed.</summary>
    Task<IReadOnlyList<LegalHoldItem>> LegalHoldsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Files whose name holds the text (3 to 100 characters), whose record the caller may read and that are not held, of the companies the caller's legal-hold right covers (S1.97, R-3089): so that a file can be held before
    /// a rule of keeping destroys it.
    /// </summary>
    Task<HoldableFiles> HoldableAsync(string name, CancellationToken cancellationToken);

    /// <summary>The files the virus scan stopped: those the caller sent, and those of the companies the caller looks after files for (<see cref="DocumentPermissions.RetentionReview"/>). Names only for whoever may know them (G26, B115).</summary>
    Task<BlockedFiles> BlockedAsync(CancellationToken cancellationToken);
}

/// <summary>A refusal of the file mechanism with the HTTP status it is answered with.</summary>
public sealed class DocumentException : Exception
{
    public DocumentException(string errorKey, int status = 400)
        : base(errorKey)
    {
        Status = status;
    }

    public DocumentException()
        : this(DocumentErrors.Invalid)
    {
    }

    public DocumentException(string message)
        : this(message, 400)
    {
    }

    public DocumentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public int Status { get; } = 400;
}
