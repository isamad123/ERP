using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>Nobody reads the change history of their own probation, whatever their role (G30; the rule of R-1750): it holds what was proposed about them and that a form exists.</summary>
internal sealed class ProbationHistoryGate(HrmDbContext db, ICurrentActor actor) : IRecordValueGate
{
    public string EntityType => "hrm.probation_records";

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var own = OwnRows.OfPerson(db, actor.UserId);
        return (await db.Set<ProbationRecord>().AsNoTracking().Where(p => ids.Contains(p.Id) && own.Any(e => e.Id == p.EmploymentId)).Select(p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
    }

    /// <summary>That something was proposed, or that a form was begun, is not said by an entry with hidden values either (R-1754).</summary>
    public Task<IReadOnlySet<Guid>> UntoldAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => RefusedAsync(ids, cancellationToken);
}

/// <summary>... nor of the form of their probation review: they read it signed, in their own sections, on the form's page (G30).</summary>
internal sealed class ProbationFormHistoryGate(HrmDbContext db, ICurrentActor actor) : IRecordValueGate
{
    public string EntityType => "hrm.form_responses";

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var own = OwnRows.OfPerson(db, actor.UserId);
        return (await db.Set<FormResponse>().AsNoTracking().Where(r => ids.Contains(r.Id) && r.ContextType == FormValues.ContextProbation && own.Any(e => e.Id == r.SubjectEmploymentId))
            .Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
    }

    /// <summary>That something was proposed, or that a form was begun, is not said by an entry with hidden values either (R-1754).</summary>
    public Task<IReadOnlySet<Guid>> UntoldAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => RefusedAsync(ids, cancellationToken);
}
