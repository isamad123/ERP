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
internal class LetterWorkflowHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public virtual string DocumentType => LetterEvents.DocumentType;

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
                var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
                // Nobody approves an amount they may not read (G9, R-3303): the letter does not open for them. Sending back and rejecting stay possible.
                if (row.ContainsSalary && !await services.GetRequiredService<LetterAccess>().HasSalaryRightAsync(employment, cancellationToken).ConfigureAwait(false))
                {
                    throw new WorkflowException(LetterErrors.ApproverSalaryRight);
                }

                row.Status = LetterStatuses.Approved;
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

/// <summary>The same end for a letter that states the salary (document type <c>hrm.salary_letter</c>, G9, R-3303): a type of its own, so that its route goes to people who may see salaries, in customers that keep their own route for the others too.</summary>
internal sealed class SalaryLetterWorkflowHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : LetterWorkflowHandler(services, clock, actor)
{
    public override string DocumentType => LetterEvents.SalaryDocumentType;
}
