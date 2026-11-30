using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance;

/// <summary>
/// The end of the approval of a goal (document type <c>hrm.goal</c>, slice S1.49a Build item 2; FR-HRM-PRF-02, FR-XM-32: the kernel never lets the requester or the owner decide),
/// on the deciding transaction and under the cycle's lock. Approved: the goal is agreed; a new version of an approved goal replaces the earlier row (which keeps its history,
/// marked superseded), takes over its progress and its sub-goals, and the owner's place in the cycle is marked goals set. Rejected, returned or withdrawn: a first version goes
/// back to draft (the owner may change it and ask again), a new version is cancelled and the earlier row stays in force. A goal that is no longer waiting, or whose cycle was closed
/// meanwhile, is left as it is (the decision itself still goes through).
/// </summary>
internal sealed class GoalHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => PerformanceEvents.GoalDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var goal = await db.Set<Goal>().FirstOrDefaultAsync(g => g.Id == outcome.DocumentId && g.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.performance.goal_unknown");
        if (goal.CycleId is { } cycleId)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(cycleId)}, 0))", cancellationToken).ConfigureAwait(false);
            await db.Entry(goal).ReloadAsync(cancellationToken).ConfigureAwait(false);
            var cycleStatus = await db.Set<ReviewCycle>().AsNoTracking().Where(c => c.Id == cycleId).Select(c => c.Status).FirstAsync(cancellationToken).ConfigureAwait(false);
            if (cycleStatus == PerformanceStatus.Closed)
            {
                return;
            }
        }

        if (goal.Status != PerformanceStatus.Draft || goal.WorkflowInstanceId is null)
        {
            return;
        }

        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            goal.Status = PerformanceStatus.GoalAgreed;
            goal.ApprovedAt = now;
            if (goal.PreviousGoalId is { } previousId)
            {
                var previous = await db.Set<Goal>().FirstAsync(g => g.Id == previousId, cancellationToken).ConfigureAwait(false);
                previous.SupersededAt = now;
                EmploymentApplier.Bump(previous, now, actor.UserId);
                goal.ProgressPct = previous.ProgressPct;
                goal.Actual = previous.Actual;
                goal.Status = previous.Status == PerformanceStatus.GoalInProgress ? PerformanceStatus.GoalInProgress : PerformanceStatus.GoalAgreed;
                var below = await db.Set<Goal>().Where(g => g.ParentGoalId == previous.Id && g.SupersededAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var child in below)
                {
                    child.ParentGoalId = goal.Id;
                    EmploymentApplier.Bump(child, now, actor.UserId);
                }
            }

            if (goal.OwnerEmploymentId is { } owner && goal.CycleId is { } cycle)
            {
                var participant = await db.Set<ReviewParticipant>().FirstOrDefaultAsync(p => p.CycleId == cycle && p.EmploymentId == owner, cancellationToken).ConfigureAwait(false);
                if (participant is { Status: PerformanceStatus.NotStarted })
                {
                    participant.Status = PerformanceStatus.GoalsSet;
                    EmploymentApplier.Bump(participant, now, actor.UserId);
                }
            }
        }
        else if (goal.PreviousGoalId is not null)
        {
            goal.Status = PerformanceStatus.GoalCancelled;
        }
        else
        {
            goal.WorkflowInstanceId = null;
        }

        EmploymentApplier.Bump(goal, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
