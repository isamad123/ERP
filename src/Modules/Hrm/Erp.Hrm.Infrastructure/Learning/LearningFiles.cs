using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning;

/// <summary>
/// Certificates and proofs of a person's learning (slice S1.50a Build item 4; FR-HRM-LND-03, FR-KRN-DOC-01; owner type <c>hrm.learning_uploads</c>, owner id the
/// employment, CR-114). The files are uploaded first and then named on a learning record. Readers of the person's learning records inside the data scope of
/// their grant may read when their role shows personal fields of a learning record (S1.84a, R-2280); the people who may record learning for the person (HR, a manager for the team) may add and delete; the person may read their own.
/// </summary>
internal sealed class LearningFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IAttachmentOwner
{
    public string OwnerType => LearningEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var target = new LearningRecord { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        var own = employment.UserRef == actor.UserId;
        var reader = await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(target, LearningRecordAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false)
            && (own || await RecordFileRules.ShownAsync(fields, RecordFileRules.LearningRecords, LearningRecordAccess.Scope, "read", target, cancellationToken).ConfigureAwait(false));
        var recorder = await permissions.HasPermissionAsync(LearningPermissions.Record, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(target, LearningRecordAccess.Scope, "record", source, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(employment.CompanyId, reader || recorder || own, recorder, reader || recorder);
    }
}
