using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance;

/// <summary>
/// Evidence of a goal's progress (slice S1.49a Build item 3; FR-HRM-PRF-02, FR-KRN-DOC-01; owner type <c>hrm.goals</c>, owner id the goal, CR-114). Files are uploaded first and then
/// named on a progress update. Readers of the goal inside the data scope of their grant may read when their role shows personal fields of a goal (S1.84a, R-2280); the owner and whoever may manage the goal inside their data scope may add and delete.
/// </summary>
internal sealed class PerformanceFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IAttachmentOwner
{
    public string OwnerType => PerformanceEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var goal = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (goal is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var own = goal.OwnerEmploymentId is { } owner && await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == owner && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false);
        var reader = await permissions.HasPermissionAsync(PerformancePermissions.ReadGoals, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(goal, GoalAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false)
            && (own || await RecordFileRules.ShownAsync(fields, RecordFileRules.Goals, GoalAccess.Scope, "read", goal, cancellationToken).ConfigureAwait(false));
        var writer = await permissions.HasPermissionAsync(PerformancePermissions.RecordProgress, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(goal, GoalAccess.Scope, "manage", source, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(goal, GoalAccess.Scope.AskedBy(PerformancePermissions.RecordProgress), "record", source, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(goal.CompanyId, reader || writer || own, writer, reader || writer);
    }
}
