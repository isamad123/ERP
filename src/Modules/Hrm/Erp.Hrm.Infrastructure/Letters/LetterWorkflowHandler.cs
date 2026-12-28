using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// The end of the approval of a letter (document type <c>hrm.letter</c>, slice S1.24b; FR-HRM-DOC-05, FR-XM-32: the kernel never lets the requester or the employee decide), on the
/// deciding transaction. Approved: the letter is approved and whoever drafted it is told; issuing is a separate step. Returned: back to draft. Rejected or withdrawn: cancelled
/// (no number was given yet).
/// </summary>
internal sealed class LetterWorkflowHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => LetterEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<EmployeeLetter>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException(LetterErrors.WrongStatus);
        if (!ReturnedRequests.GoesOn(outcome, row.Status == LetterStatuses.PendingApproval, row.Status == LetterStatuses.Draft && row.WorkflowInstanceId == outcome.InstanceId, LetterErrors.WrongStatus))
        {
            return;
        }

        var now = clock.UtcNow;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                row.Status = LetterStatuses.Approved;
                var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
                var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
                applier.RaiseFor(LetterEvents.Approved, "hrm.employee_letter", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["letter_id"] = row.Id,
                    ["company_id"] = row.CompanyId,
                    ["employee_no"] = employment.EmployeeNo,
                    ["letter_type"] = row.LetterType,
                    ["requested_by_user_id"] = row.CreatedBy,
                    ["link"] = $"/people/letters?letter={row.Id}",
                });
                break;
            case WorkflowOutcomes.Returned:
                row.Status = LetterStatuses.Draft;
                break;
            default:
                row.Status = LetterStatuses.Cancelled;
                row.CancelledAt = now;
                row.CancelReason = outcome.Comment;
                break;
        }

        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
