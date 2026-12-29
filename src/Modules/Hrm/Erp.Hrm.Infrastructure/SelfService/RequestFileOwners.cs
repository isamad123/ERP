using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The proof files of a change of personal data (G14, R-3691; FR-HRM-WSP-20; owner type <c>hrm.change_requests</c>). The employee the change is about and whoever asked for it add and
/// remove files while it waits (a returned one waits too). They, the approver with an open task and the readers of change requests whose data scope covers it and whose role shows the files
/// read them. A certificate shows a family matter, so every file is sensitive; a camera's place of the shot is removed.
/// </summary>
internal sealed class ChangeRequestFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IWorkflowQueries approvals, IFieldAccess fields)
    : IAttachmentOwner, ISensitiveFilesOwner, IImageMetadataStrippingOwner
{
    public string OwnerType => SelfServiceNames.ChangeFiles;

    public bool FilesAreSensitive => true;

    public bool StripsImageMetadata => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var r = await db.Set<ChangeRequest>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (r is null)
        {
            return null;
        }

        var employee = await db.Set<Employment>().AsNoTracking().Where(x => x.Id == r.EmploymentId).Select(x => x.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var party = employee == actor.UserId || r.CreatedBy == actor.UserId;
        var approver = !party && (await approvals.OpenApprovalsOfAsync(actor.UserId, null, cancellationToken).ConfigureAwait(false)).TasksToDecide
            .Any(t => t.DocumentId == r.Id && t.DocumentType == SelfServiceNames.ChangeDocumentType);
        var reader = !party && !approver
            && await permissions.HasPermissionAsync("hrm.change_requests.read", cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(r, ChangeRequestAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && await RecordFileRules.ShownAsync(fields, RecordFileRules.ChangeRequests, ChangeRequestAccess.Scope, "read", r, cancellationToken).ConfigureAwait(false);
        var read = party || approver || reader;
        return new AttachmentOwnerAccess(r.CompanyId, read, party && r.Status == "submitted", read);
    }
}

/// <summary>
/// The files of an HR request (G14, R-3692; FR-HRM-MOB-101; owner type <c>hrm.service_requests</c>): the person who asked and whoever handles it (the right to handle this very request, and
/// never one's own as handler) read and add them; adding stops when the request is answered or cancelled.
/// </summary>
internal sealed class ServiceRequestFileOwner(HrmDbContext db, ICurrentActor actor, IDataScopeFilter scope) : IAttachmentOwner, ISensitiveFilesOwner, IImageMetadataStrippingOwner
{
    public string OwnerType => SelfServiceNames.ServiceFiles;

    public bool FilesAreSensitive => true;

    public bool StripsImageMetadata => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var r = await db.Set<ServiceRequest>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (r is null)
        {
            return null;
        }

        var employee = await db.Set<Employment>().AsNoTracking().Where(x => x.Id == r.EmploymentId).Select(x => x.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var party = employee == actor.UserId;
        var handler = !party && await scope.AllowsActionAsync(r, ServiceRequestAccess.Scope, SelfServicePermissions.ServiceHandle, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var read = party || handler;
        return new AttachmentOwnerAccess(r.CompanyId, read, read && r.Status is "submitted" or "in_progress", read);
    }
}
