using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Learning;

/// <summary>
/// The end of the approval of an enrolment (document type <c>hrm.enrolment</c>, slice S1.50a Build item 3; FR-HRM-LND-02, FR-XM-32: the kernel never lets the
/// requester or the employee decide), on the deciding transaction and under the session's lock, so two approvals can never take the last seat. Approved: the
/// person gets a seat when one is free (enrolled, and told), else a place on the waitlist (waitlisted, in the order of approval). Rejected, returned,
/// withdrawn or cancelled: withdrawn with the reason. A request whose session was cancelled or has begun in the meantime is withdrawn too (the decision still
/// goes through: the approver is not blocked). A request that is no longer waiting is left as it is.
/// </summary>
internal sealed class EnrolmentHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => LearningEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<SessionEnrollment>().FirstOrDefaultAsync(e => e.Id == outcome.DocumentId && e.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.learning.enrolment_not_found");
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({LearningLock.Key(row.SessionId)}, 0))", cancellationToken).ConfigureAwait(false);
        await db.Entry(row).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (row.Status != LearningStatus.Requested)
        {
            return; // withdrawn or ended meanwhile (for example the session was cancelled): nothing left to decide
        }

        var now = clock.UtcNow;
        var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == row.SessionId, cancellationToken).ConfigureAwait(false);
        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), Policies.PolicyResolver.For(db, services));
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            if (session.Status != LearningStatus.Open || session.StartAt <= now)
            {
                row.Status = LearningStatus.Withdrawn;
                row.EndReason = session.Status == LearningStatus.Cancelled ? "session_cancelled" : "session_closed";
            }
            else
            {
                var taken = await LearningSeats.TakenAsync(db, session.Id, cancellationToken).ConfigureAwait(false);
                var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, cancellationToken).ConfigureAwait(false);
                if (Application.Learning.LearningRules.SeatFree(session.Capacity, taken))
                {
                    row.Status = LearningStatus.Enrolled;
                    var employee = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
                    LearningSeats.Raise(applier, actor.UserId, LearningEvents.EnrolmentConfirmed, session, course, employee, now);
                }
                else
                {
                    row.Status = LearningStatus.Waitlisted;
                    row.QueuedAt = now;
                }
            }
        }
        else
        {
            row.Status = LearningStatus.Withdrawn;
            row.EndReason = outcome.Outcome switch
            {
                WorkflowOutcomes.Rejected => "rejected",
                WorkflowOutcomes.Returned => "returned",
                _ => "cancelled",
            };
        }

        row.DecidedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
