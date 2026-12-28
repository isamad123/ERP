using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>Set by the parallel-run service for the comparison whose file it is storing (slice S1.62a): the row may not be saved yet. Scoped to the request; never set from request input.</summary>
internal sealed class ParallelUploading
{
    public Guid? Id { get; private set; }

    public Guid CompanyId { get; private set; }

    public IDisposable Begin(Guid id, Guid companyId)
    {
        Id = id;
        CompanyId = companyId;
        return new Scope(this);
    }

    private sealed class Scope(ParallelUploading owner) : IDisposable
    {
        public void Dispose() => owner.Id = null;
    }
}

/// <summary>
/// The retained legacy file of a comparison (owner type <c>hrm.parallel_runs</c>, slice S1.62a; sensitive: it holds pay data of people): read with the read permission, the data scope of the
/// comparison and the salary class of its summary, all of one role (S1.84a, R-2280: row by row), by whoever signs off comparisons of that company or has a role that also shows its personal fields; only the parallel-run service adds one, in the call that imports it.
/// </summary>
internal sealed class ParallelFileOwner(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ICallerAccess caller, ParallelUploading uploading) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => ParallelNames.OwnerType;

    /// <summary>The file of the earlier payroll states what every person in it was paid (S1.76b, FR-HRM-MSEC-09, R-2318).</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (uploading.Id == ownerId)
        {
            return new AttachmentOwnerAccess(uploading.CompanyId, true, true, true);
        }

        var row = await db.Set<ParallelRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var read = await permissions.HasPermissionAsync(ParallelPermissions.Read, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, ParallelRunAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var salary = read && (await fields.PlanAsync(ParallelRunAccess.Fields, ParallelRunAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false)).OfCovered(row).Of("summary") >= FieldAccessLevel.ReadOnly;
        var shown = salary && (await caller.CoversCompanyAsync(ParallelPermissions.Signoff, row.CompanyId, cancellationToken).ConfigureAwait(false) // of this company (review S1.84 M1)
            || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.ParallelRuns, ParallelRunAccess.Scope, "read", row, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(row.CompanyId, shown, false, shown);
    }
}
