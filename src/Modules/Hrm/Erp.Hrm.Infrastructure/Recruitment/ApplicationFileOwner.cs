using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Set by the careers service for the application whose files it is storing (slice S1.66a): the row does not exist yet, because an application is stored only once
/// its files passed (R-700). Scoped to the request; never set from request input.
/// </summary>
internal sealed class ApplicationUploading
{
    public Guid? Id { get; private set; }

    public Guid CompanyId { get; private set; }

    public IDisposable Begin(Guid id, Guid companyId)
    {
        Id = id;
        CompanyId = companyId;
        return new Scope(this);
    }

    private sealed class Scope(ApplicationUploading owner) : IDisposable
    {
        public void Dispose() => owner.Id = null;
    }
}

/// <summary>
/// Resumes and documents of an application (owner type <c>hrm.applications</c>, slice S1.66 Build item 3; FR-HRM-REC-03): a recruiter with the application read
/// permission, the application in scope and a role that shows personal fields of an application (S1.84a, R-2280) reads them, and needs the candidate read permission for these sensitive files; nobody adds or replaces one through the
/// attachment API (only the careers service, while it stores a new application). The kernel serves a file only once its scan passed.
/// </summary>
internal sealed class ApplicationFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ApplicationUploading uploading) : IAttachmentOwner
{
    public string OwnerType => RecruitmentNames.ApplicationOwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (uploading.Id == ownerId)
        {
            return new AttachmentOwnerAccess(uploading.CompanyId, true, true, false); // the kernel asks read access of every owner; only the careers service sets this, for the file it stores
        }

        var row = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        if (await OwnApplications.OnPostingAsync(db, row.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return new AttachmentOwnerAccess(row.CompanyId, false, false, false); // R-3959
        }

        var read = await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, ApplicationAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.Applications, ApplicationAccess.Scope, "read", row, cancellationToken).ConfigureAwait(false);
        var sensitive = read && await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(row, ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false); // of this application (S1.84c, R-2600)
        return new AttachmentOwnerAccess(row.CompanyId, read && sensitive, false, sensitive);
    }
}
