using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Publications;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>
/// Set by the publication service for the publication whose file it is storing (slice S1.24c): the row may not exist yet (the file is part of the record from the start). Scoped to the
/// request; never set from request input.
/// </summary>
internal sealed class PublicationUploading
{
    public Guid? Id { get; private set; }

    public Guid CompanyId { get; private set; }

    public IDisposable Begin(Guid id, Guid companyId)
    {
        Id = id;
        CompanyId = companyId;
        return new Scope(this);
    }

    private sealed class Scope(PublicationUploading owner) : IDisposable
    {
        public void Dispose() => owner.Id = null;
    }
}

/// <summary>
/// Files of a publication (owner type <c>hrm.policy_publications</c>, slice S1.24c; files follow their record): HR with the read permission and scope reads them, the people it reaches read
/// the file of a published one, and only the publication service adds one (the file is stored in the same call that makes or changes the draft).
/// </summary>
internal sealed class PublicationAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, PublicationUploading uploading) : IAttachmentOwner
{
    public string OwnerType => PublicationEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (uploading.Id == ownerId)
        {
            return new AttachmentOwnerAccess(uploading.CompanyId, true, true, false);
        }

        var row = await db.Set<PolicyPublication>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var hr = await permissions.HasPermissionAsync(PublicationPermissions.Read, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, PolicyPublicationAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var user = actor.UserId;
        var reached = !hr && row.Status is PublicationStatuses.Published or PublicationStatuses.Withdrawn or PublicationStatuses.Superseded
            && await permissions.HasPermissionAsync(PublicationPermissions.Acknowledge, cancellationToken).ConfigureAwait(false)
            && await (from a in db.Set<PolicyAudience>().AsNoTracking()
                      join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                      where a.PublicationId == ownerId && e.UserRef == user
                      select a.Id).AnyAsync(cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(row.CompanyId, hr || reached, false, false);
    }
}
