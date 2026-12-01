using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// Files of a compliance task (owner type <c>hrm.compliance_tasks</c>, slice S1.46a; files follow their record): the proof of filing. Whoever may read tasks within their data scope may read the files;
/// whoever may update tasks may add a file while the task is open. A filed task keeps the file that was checked. Proof files are sensitive (their downloads are in the access log).
/// </summary>
internal sealed class ComplianceFileOwner(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope) : IAttachmentOwner
{
    public string OwnerType => ComplianceEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<ComplianceTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var canRead = await permissions.HasPermissionAsync(CompliancePermissions.TasksRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, ComplianceTaskAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var canWrite = canRead && ComplianceStatuses.IsOpen(row.Status) && await permissions.HasPermissionAsync(CompliancePermissions.TasksUpdate, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, ComplianceTaskAccess.Scope, "update", source, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(row.CompanyId, canRead, canWrite, canRead);
    }
}
