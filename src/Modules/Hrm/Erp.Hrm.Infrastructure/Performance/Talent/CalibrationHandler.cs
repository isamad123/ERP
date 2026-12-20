using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Talent;

/// <summary>
/// The end of a calibration request (document type <c>hrm.calibration</c>; FR-HRM-PRF-05, FR-XM-32: the kernel never lets the proposer or the person calibrated decide). Approved: the adjustment is
/// approved and the effective rating changes; with a guideline that is <c>enforce</c> the approval is refused (the deciding transaction rolls back, the approver sees why) when it would put a
/// rating over the limit the customer set. Rejected, returned or cancelled: the adjustment is rejected or withdrawn. The review's own rating is never touched.
/// </summary>
internal sealed class CalibrationHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => TalentEvents.CalibrationDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<CalibrationAdjustment>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.talent.adjustment_unknown");
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(row.CycleId)}, 0))", cancellationToken).ConfigureAwait(false);
        await db.Entry(row).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (row.Status != "pending")
        {
            return;
        }

        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == row.CycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                throw new WorkflowException(TalentRules.CycleClosed);
            }

            var guideline = TalentRules.ParseGuideline(cycle.CalibrationGuideline?.RootElement);
            if (guideline is { Enforce: true })
            {
                var participants = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == row.CycleId && p.SignedOffAt != null && p.FinalRating != null)
                    .Select(p => new { p.Id, p.FinalRating }).ToListAsync(cancellationToken).ConfigureAwait(false);
                var approved = await db.Set<CalibrationAdjustment>().AsNoTracking().Where(a => a.CycleId == row.CycleId && a.Status == "approved").OrderBy(a => a.DecidedAt).ThenBy(a => a.Id)
                    .Select(a => new { a.ParticipantId, a.NewRating }).ToListAsync(cancellationToken).ConfigureAwait(false);
                var effective = participants.ToDictionary(p => p.Id, p => p.FinalRating!);
                foreach (var a in approved)
                {
                    effective[a.ParticipantId] = a.NewRating;
                }

                effective[row.ParticipantId] = row.NewRating;
                if (TalentRules.Breaches(guideline, TalentRules.Counts(effective.Values)).Count > 0)
                {
                    throw new WorkflowException(TalentRules.GuidelineBroken);
                }
            }
        }

        row.Status = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => "approved",
            WorkflowOutcomes.Cancelled => "withdrawn",
            _ => "rejected",
        };
        row.DecidedAt = now;
        row.DecidedBy = outcome.DecidedBy;
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = TalentEvents.CalibrationDecided,
            AggregateType = "hrm.calibration_adjustments",
            AggregateId = row.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["adjustment_id"] = row.Id, ["cycle_id"] = row.CycleId, ["participant_id"] = row.ParticipantId, ["employment_id"] = row.EmploymentId, ["company_id"] = row.CompanyId, ["status"] = row.Status,
            }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
