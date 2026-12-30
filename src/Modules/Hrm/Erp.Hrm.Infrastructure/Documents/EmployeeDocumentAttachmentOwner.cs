using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// Files of a vault entry (owner type <c>hrm.employee_documents</c>, slice S1.24a, ruling Q23 of S1.11: files follow their record). Whoever may see the entry
/// (<see cref="VaultAccess"/>: read permission, data scope, the type's field class, "HR only") may read its files and, because every vault file is personal or
/// restricted, its sensitive files (their downloads are in the access log); whoever may change it (update permission and scope) may add a version while the entry is open.
/// A removed entry has no files for anyone.
/// </summary>
internal sealed class EmployeeDocumentAttachmentOwner(HrmDbContext db, VaultAccess access) : IAttachmentOwner, ITypedFilesOwner
{
    // Files are added only while the entry waits for one (S1.24a review M1): a handed-in or verified paper keeps the file that was checked.
    private static readonly string[] Open = [VaultStatuses.Requested, VaultStatuses.Rejected];

    public string OwnerType => VaultEvents.OwnerType;

    /// <summary>The file of a paper has the paper's type (G9, R-3309), so a rule of keeping for <c>national_id</c> reaches the identity cards.</summary>
    public async Task<string?> DocumentTypeAsync(Guid ownerId, CancellationToken cancellationToken) =>
        await db.Set<EmployeeDocument>().AsNoTracking().Where(r => r.Id == ownerId).Select(r => r.DocumentType).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<EmployeeDocument>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId && r.Status != VaultStatuses.Removed, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var canRead = await access.InScopeAsync(row, "read", cancellationToken).ConfigureAwait(false) && await access.VisibleAsync(row, types, cancellationToken).ConfigureAwait(false);
        var canWrite = canRead && Array.IndexOf(Open, row.Status) >= 0 && await access.InScopeAsync(row, "update", cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(row.CompanyId, canRead, canWrite, canRead);
    }
}
