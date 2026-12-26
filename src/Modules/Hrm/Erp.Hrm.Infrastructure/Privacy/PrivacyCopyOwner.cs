using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The owner of the JSON copy of a person's data (owner type <c>hrm.privacy_requests</c>, the request as owner id; review S1.53a finding 1). The copy holds every value
/// the company keeps about the person, salary and decrypted identifiers included, so only the person reads it: a user linked to one of the person's employments.
/// Nobody else does, an HR administrator included (HR keeps the PDF summary in the vault, which holds counts and reasons, no values). Files are added only while an
/// approved request is being completed, by a holder of the manage permission whose scope covers the request, never the person themself; that
/// person can also read the file until the request is completed, which is what storing it needs.
/// </summary>
internal sealed class PrivacyCopyOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public const string Type = "hrm.privacy_requests";

    public string OwnerType => Type;

    /// <summary>The copy holds the person's pay as well (S1.76b, FR-HRM-MSEC-09, R-2318).</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var row = await db.Set<PrivacyRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, ct).ConfigureAwait(false);
        if (row?.PersonId is not { } person)
        {
            return null;
        }

        var own = await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.PersonId == person && e.UserRef == actor.UserId, ct).ConfigureAwait(false);
        var canWrite = !own && row.Status == PrivacyRules.Approved && row.Kind == PrivacyRules.KindAccess
            && await permissions.HasPermissionAsync(PrivacyPermissions.Manage, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(row, PrivacyRequestAccess.Scope, "manage", new DbContextScopeSource(db), ct).ConfigureAwait(false);
        // The file mechanism stores a file only for an owner the uploader can read: the person completing the request may, only while it is being completed (status
        // approved); once completed only the person reads the copy.
        return new AttachmentOwnerAccess(row.CompanyId, own || canWrite, canWrite, own || canWrite);
    }
}
