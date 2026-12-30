using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Performance.Reviews;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// A decided calibration reaches the raises that follow the review round (gap part G34, line B162; FR-HRM-PRF-05, CMP-02): consumer <c>hrm.increment_ratings</c> of <c>hrm.calibration.decided</c>. Only a proposal
/// nobody has recommended yet takes the rating in force and the percentage suggested for it; what somebody decided on stays, and the list says that the rating is another one now. A proposal without a rating stays without one
/// (R-3882): whoever made it may not read what reviews gave. It never changes an amount.
/// </summary>
public sealed class IncrementRatingConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => TalentEvents.IncrementRatingsConsumer;

    public bool Accepts(string eventType) => eventType == TalentEvents.CalibrationDecided;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var ct = cancellationToken;
        if (!message.Payload.TryGetProperty("status", out var status) || status.GetString() != "approved")
        {
            return;
        }

        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        var participantId = message.Payload.GetProperty("participant_id").GetGuid();
        var employmentId = message.Payload.GetProperty("employment_id").GetGuid();
        var reviewCycle = message.Payload.GetProperty("cycle_id").GetGuid();
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var waiting = await (from p in db.Set<IncrementProposal>()
                             join c in db.Set<IncrementCycle>() on p.CycleId equals c.Id
                             where c.ReviewCycleId == reviewCycle && p.EmploymentId == employmentId && p.Status == IncrementRules.Proposed && p.Rating != null && (c.Status == IncrementRules.CycleDraft || c.Status == IncrementRules.CycleOpen)
                             select new { Proposal = p, c.Guidelines }).ToListAsync(ct).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return;
        }

        var outcomes = await RatingsInForce.OutcomesAsync(db, db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.Id == participantId), ct).ConfigureAwait(false);
        var outcome = outcomes.Count == 0 ? null : outcomes[0];
        foreach (var w in waiting)
        {
            var (rating, percent) = IncrementService.Suggested(outcome, w.Guidelines.RootElement);
            if (w.Proposal.Rating != rating || w.Proposal.SuggestedPercent != percent)
            {
                w.Proposal.Rating = rating;
                w.Proposal.SuggestedPercent = percent;
                EmploymentApplier.Bump(w.Proposal, clock.UtcNow, actor);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
