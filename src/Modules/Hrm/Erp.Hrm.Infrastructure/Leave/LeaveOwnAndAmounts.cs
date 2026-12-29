using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// Whether a leave request is the caller's own (R-3251): its days, hours and balance are then shown by design, as on the person's own leave page, whatever class the customer gave them.
/// </summary>
internal sealed class OwnLeaveRequest(HrmDbContext db, ICurrentActor actor) : IOwnRecord
{
    public string Table => "hrm.leave_requests";

    public async ValueTask<bool> IsOwnAsync(Guid? id, IReadOnlyList<object?> arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (id is { } request)
        {
            return await OfCallerAsync(db, actor.UserId, request, cancellationToken).ConfigureAwait(false);
        }

        // The preview of a change or of a draft names that request: somebody else's is never the caller's own (R-3433), and their own says nothing about the employment that stands beside it.
        var input = arguments.OfType<LeaveRequestInput>().FirstOrDefault();
        foreach (var about in new[] { input?.RequestId, input?.ModifiesRequestId }.OfType<Guid>())
        {
            if (!await OfCallerAsync(db, actor.UserId, about, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        // A request being made names the employment, or none: then it is the caller's own (LeaveRequestService).
        return input is not null
            && (input.EmploymentId is not { } employment || await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employment && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false));
    }

    public static Task<bool> OfCallerAsync(HrmDbContext db, Guid user, Guid request, CancellationToken ct) =>
        (from r in db.Set<LeaveRequest>().AsNoTracking()
         join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
         where r.Id == request && e.UserRef == user
         select r.Id).AnyAsync(ct);
}

/// <summary>
/// Who reads the days of a leave request in its approval once the customer classed them as pay (R-3252), besides the person who decides it: the person themselves, and whoever may read the field of that request.
/// </summary>
internal sealed class LeaveDaysAmounts(HrmDbContext db, ICurrentActor actor, IFieldAccess fields, string documentType) : IWorkflowAmountAccess
{
    public string DocumentType => documentType;

    public async Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken) =>
        await OwnLeaveRequest.OfCallerAsync(db, actor.UserId, documentId, cancellationToken).ConfigureAwait(false)
        || (await db.Set<LeaveRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false) is { } request
            && await ShowsAsync(request, "days", cancellationToken).ConfigureAwait(false) && await ShowsAsync(request, "hours", cancellationToken).ConfigureAwait(false)); // the request holds both (R-3236)

    private async Task<bool> ShowsAsync(LeaveRequest request, string field, CancellationToken ct) =>
        (await fields.LevelAsync(LeaveRequestAccess.Fields, LeaveRequestAccess.Scope, request, field, new DbContextScopeSource(db), ct).ConfigureAwait(false)).Shows();
}
