using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// Nobody reads the change history of their own separation, whatever their role (review S1.71c H1, R-1750): it holds HR's note, reason and waiver, and it exists while an exit HR recorded
/// still waits. The person reads their own exit through <c>/api/hrm/my/separation</c> and <c>/api/hrm/me/exit</c>, which apply <c>MyExitRules</c>.
/// </summary>
internal sealed class SeparationHistoryGate(HrmDbContext db, ICurrentActor actor) : IRecordValueGate
{
    public string EntityType => "hrm.separations";

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var mine = OwnRows.OfPerson(db, actor.UserId); // any employment of the person, with or without a sign-in of its own (R-3352)
        var own = await db.Set<Separation>().AsNoTracking().Where(s => ids.Contains(s.Id) && mine.Any(e => e.Id == s.EmploymentId))
            .Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return own.ToHashSet();
    }

    /// <summary>An exit the company recorded and nobody accepted yet does not exist for the person (R-1748): not even an entry with hidden values.</summary>
    public async Task<IReadOnlySet<Guid>> UntoldAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var mine = OwnRows.OfPerson(db, actor.UserId);
        var own = await db.Set<Separation>().AsNoTracking().Where(s => ids.Contains(s.Id) && mine.Any(e => e.Id == s.EmploymentId)).Select(s => new { s.Id, s.Kind, s.CreatedBy, s.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return own.Where(s => !MyExitRules.Shown(MyExitRules.SentByAnyOf(s.Kind, s.CreatedBy, users), s.Status)).Select(s => s.Id).ToHashSet();
    }
}
