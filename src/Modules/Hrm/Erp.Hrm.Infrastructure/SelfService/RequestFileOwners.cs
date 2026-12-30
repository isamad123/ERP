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
/// The proof files of a change of personal data (G14, R-3691, R-3750; FR-HRM-WSP-20; owner type <c>hrm.change_requests</c>). The employee the change is about adds files while it waits (a
/// returned one waits too); whoever asked for somebody else counts only while the request waits and while they could still ask for that person. Each removes only their own. They, the approver with an open task and the readers of change requests whose data scope covers it and whose role shows the files
/// read them. A certificate shows a family matter, so every file is sensitive; a camera's place of the shot is removed.
/// </summary>
internal sealed class ChangeRequestFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IWorkflowQueries approvals, IFieldAccess fields)
    : IAttachmentOwner, ISensitiveFilesOwner, IImageMetadataStrippingOwner, IOwnFileChangesOwner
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
        var party = employee == actor.UserId
            || (r.CreatedBy == actor.UserId && r.Status == "submitted" && await MayStillAskAsync(r.EmploymentId, cancellationToken).ConfigureAwait(false));
        var approver = !party && await approvals.AwaitsCallerAsync(SelfServiceNames.ChangeDocumentType, r.Id, cancellationToken).ConfigureAwait(false);
        var reader = !party && !approver
            && await permissions.HasPermissionAsync("hrm.change_requests.read", cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(r, ChangeRequestAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && await RecordFileRules.ShownAsync(fields, RecordFileRules.ChangeRequests, ChangeRequestAccess.Scope, "read", r, cancellationToken).ConfigureAwait(false);
        var read = party || approver || reader;
        return new AttachmentOwnerAccess(r.CompanyId, read, party && r.Status == "submitted", read);
    }

    /// <summary>The right to ask for a team member, and the member within its reach, as they stand now.</summary>
    private async Task<bool> MayStillAskAsync(Guid employmentId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.TeamRequest, ct).ConfigureAwait(false))
        {
            return false;
        }

        var reached = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, SelfServicePermissions.TeamRequest, new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return await reached.AnyAsync(e => e.Id == employmentId && (e.Status == "pre_joining" || e.Status == "active" || e.Status == "on_notice"), ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The files of an HR request (G14, R-3692; FR-HRM-MOB-101; owner type <c>hrm.service_requests</c>): the person who asked and whoever handles it (the right to handle this very request, and
/// never one's own as handler) read and add them, and each removes only their own; adding stops when the request is answered or cancelled. Once somebody else than the person has added a
/// file (it may state pay), a phone needs what a payslip needs (R-3755).
/// </summary>
internal sealed class ServiceRequestFileOwner(HrmDbContext db, ICurrentActor actor, IDataScopeFilter scope, IRecordFiles files)
    : IAttachmentOwner, ISensitiveFilesOwner, IImageMetadataStrippingOwner, IOwnFileChangesOwner, IDeviceGatedAttachmentOwner
{
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<bool> AsksAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var requester = await db.Set<ServiceRequest>().AsNoTracking().Where(x => x.Id == ownerId)
            .Join(db.Set<Employment>().AsNoTracking(), x => x.EmploymentId, e => e.Id, (x, e) => new { e.UserRef }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return requester is not null && await files.AddedByOthersAsync(SelfServiceNames.ServiceFiles, ownerId, requester.UserRef ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
    }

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
