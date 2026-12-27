using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// Files of a letter (owner type <c>hrm.employee_letters</c>, slice S1.24b; files follow their record): the generated PDF. Whoever may see the letter
/// (<see cref="LetterAccess"/>) may read its files, sensitive ones included (every download of a sensitive file is in the access log); a file is added only
/// while the letter is a draft or approved by someone who may change it, or by the letter service for the letter it is issuing.
/// </summary>
internal sealed class LetterAttachmentOwner(HrmDbContext db, LetterAccess access, LetterIssuing issuing) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => LetterEvents.OwnerType;

    /// <summary>A letter that states the salary is a view of the person's pay on a phone (S1.76b, FR-HRM-MSEC-09, R-2318); every other letter is not asked for.</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<bool> AsksAsync(Guid ownerId, CancellationToken cancellationToken) =>
        !issuing.Allows(ownerId) && await db.Set<EmployeeLetter>().AsNoTracking().AnyAsync(r => r.Id == ownerId && r.ContainsSalary, cancellationToken).ConfigureAwait(false);

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<EmployeeLetter>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var service = issuing.Allows(row.Id);
        var canRead = service || (await access.InScopeAsync(row, "read", cancellationToken).ConfigureAwait(false) && await access.VisibleAsync(row, cancellationToken).ConfigureAwait(false));
        var open = row.Status is LetterStatuses.Draft or LetterStatuses.Approved;
        var canWrite = open && (service || (canRead && await access.IsHrOfAsync(row, cancellationToken).ConfigureAwait(false) && await access.InScopeAsync(row, "update", cancellationToken).ConfigureAwait(false)));
        return new AttachmentOwnerAccess(row.CompanyId, canRead, canWrite, canRead);
    }
}
