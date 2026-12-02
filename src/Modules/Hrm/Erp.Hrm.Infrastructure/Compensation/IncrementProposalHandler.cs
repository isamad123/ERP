using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// The end of the approval of an increment proposal (document type <c>hrm.increment_proposal</c>, slice S1.44a Build item 2; FR-HRM-CMP-02, FR-XM-32: the kernel never lets the
/// employee, the manager who recommended or the HR reviewer decide), on the deciding transaction. Approved: the raise is checked against the cycle's budget again with the raises
/// committed so far and refused (400 with its key) when it would go beyond it and no exception is recorded (Q1); otherwise the proposal is approved. Rejected: rejected.
/// Returned, withdrawn or cancelled: back to the manager's recommendation so HR can review it again. A proposal that is no longer waiting is left as it is. The raise is not applied
/// here: the bulk application writes the compensation revision (held for a second person while <c>hrm.pay.change_approval</c> is on).
/// </summary>
internal sealed class IncrementProposalHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => IncrementEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var proposal = await db.Set<IncrementProposal>().FirstOrDefaultAsync(p => p.Id == outcome.DocumentId && p.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.comp.proposal_not_found");
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.increment_cycles where id = {proposal.CycleId} for update", cancellationToken).ConfigureAwait(false);
        await db.Entry(proposal).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (proposal.Status != IncrementRules.HrReviewed)
        {
            return; // decided or taken back meanwhile: nothing left to decide
        }

        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            // Nobody approves their own raise (the kernel's route repeats it: the employee is a subject of the request).
            if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == proposal.EmploymentId && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false))
            {
                throw new WorkflowException(IncrementRules.OwnIncrement);
            }

            var cycle = await db.Set<IncrementCycle>().AsNoTracking().FirstAsync(c => c.Id == proposal.CycleId, cancellationToken).ConfigureAwait(false);
            var committed = await db.Set<IncrementProposal>().AsNoTracking().Where(p => p.CycleId == cycle.Id && p.Id != proposal.Id && (p.Status == IncrementRules.Approved || p.Status == IncrementRules.Applied))
                .Select(p => p.ProposedAmount - p.CurrentAmount).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (IncrementRules.ExceedsBudget(cycle.BudgetAmount, committed.Sum(), IncrementRules.Raise(proposal.CurrentAmount, proposal.ProposedAmount)) && cycle.ExceptionApprovedAt is null)
            {
                throw new WorkflowException(IncrementRules.OverBudget);
            }

            proposal.Status = IncrementRules.Approved;
        }
        else
        {
            proposal.Status = outcome.Outcome == WorkflowOutcomes.Rejected ? IncrementRules.Rejected : IncrementRules.Recommended;
        }

        EmploymentApplier.Bump(proposal, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
