using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

/// <summary>
/// The end of the sign-off of a review (document type <c>hrm.review_signoff</c>, slice S1.49b Build item 7; FR-HRM-PRF-09, FR-XM-32: the kernel never lets the requester or the person reviewed decide), on
/// the deciding transaction and under the cycle's lock. Approved (HR's final decision): the participant is signed off with the final score (the manager's weighted score, exact) and the final rating
/// (that score rounded to the form's rating scale), the responses of every reviewer are locked for good, and <c>hrm.review.completed</c> is raised (no rating in the event: other modules read outcomes through
/// <see cref="IReviewOutcomes"/>). Rejected, returned or withdrawn: the request is cleared so the manager may correct and ask again.
/// </summary>
internal sealed class ReviewSignoffHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => ReviewEvents.SignoffDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var p = await db.Set<ReviewParticipant>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.performance.participant_unknown");
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(p.CycleId)}, 0))", cancellationToken).ConfigureAwait(false);
        await db.Entry(p).ReloadAsync(cancellationToken).ConfigureAwait(false);
        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, cancellationToken).ConfigureAwait(false);
        if (cycle.Status == PerformanceStatus.Closed || p.SignedOffAt is not null || p.SignoffInstanceId is null)
        {
            return;
        }

        var now = clock.UtcNow;
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            p.SignoffInstanceId = null;
            p.SignoffRequestedAt = null;
            EmploymentApplier.Bump(p, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var manager = await (from a in db.Set<ReviewAssignment>().AsNoTracking()
                             join r in db.Set<FormResponse>().AsNoTracking() on a.FormResponseId equals r.Id
                             where a.ParticipantId == p.Id && a.ReviewType == "manager" && a.Status == "submitted" && r.Score != null && (r.Status == "submitted" || r.Status == "locked")
                             orderby r.SubmittedAt
                             select new { r.Score, r.FormVersionId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException(ReviewRules.NothingToSign);
        var version = await db.Set<FormVersion>().AsNoTracking().FirstAsync(v => v.Id == manager.FormVersionId, cancellationToken).ConfigureAwait(false);
        var schema = FormRules.ParseSchema(version.Schema.RootElement).Schema;
        p.FinalScore = manager.Score;
        p.FinalRating = ReviewRules.FinalRating(manager.Score!.Value, schema is null ? null : ReviewRules.RatingScale(schema));
        p.SignedOffAt = now;
        p.Status = "signed_off";
        EmploymentApplier.Bump(p, now, actor.UserId);

        // Every answer of this review is locked for good (FR-XM-05): a submitted response is immutable once its review is signed off.
        var responses = await (from a in db.Set<ReviewAssignment>()
                               join r in db.Set<FormResponse>() on a.FormResponseId equals r.Id
                               where a.ParticipantId == p.Id && r.Status == "submitted"
                               select r).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var response in responses)
        {
            response.Status = "locked";
            EmploymentApplier.Bump(response, now, actor.UserId);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var subject = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == p.EmploymentId, cancellationToken).ConfigureAwait(false);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = ReviewEvents.Completed,
            AggregateType = ReviewEvents.ParticipantAggregateType,
            AggregateId = p.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["participant_id"] = p.Id,
                ["cycle_id"] = cycle.Id,
                ["cycle_name"] = cycle.Name,
                ["employment_id"] = p.EmploymentId,
                ["employee_no"] = subject.EmployeeNo,
                ["employee_user_id"] = subject.UserRef,
                ["company_id"] = p.CompanyId,
                ["signed_off_at"] = now,
                ["link"] = "/performance/reviews/" + p.Id.ToString("D"),
            }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
