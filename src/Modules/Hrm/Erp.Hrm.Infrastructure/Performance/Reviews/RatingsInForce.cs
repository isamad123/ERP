using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

/// <summary>
/// The one reader of the rating to work with (gap part G34, line B162; FR-HRM-PRF-05, PRF-09): the newest approved calibration of a signed-off review, else the review's own final rating, which never changes.
/// Calibration, the person's result, the list of outcomes and the raises all ask here. It checks no permission: whoever calls it judges who may see a rating.
/// </summary>
internal static class RatingsInForce
{
    /// <summary>The rating in force of each of these reviews that is signed off and has a rating, by participant.</summary>
    public static async Task<Dictionary<Guid, string>> OfAsync(HrmDbContext db, IQueryable<ReviewParticipant> participants, CancellationToken ct)
    {
        var signed = participants.Where(p => p.SignedOffAt != null && p.FinalRating != null);
        var ratings = await signed.Select(p => new { p.Id, p.FinalRating }).ToDictionaryAsync(p => p.Id, p => p.FinalRating!, ct).ConfigureAwait(false);
        var approved = await db.Set<CalibrationAdjustment>().AsNoTracking().Where(a => a.Status == "approved" && signed.Any(p => p.Id == a.ParticipantId)).OrderBy(a => a.DecidedAt).ThenBy(a => a.Id)
            .Select(a => new { a.ParticipantId, a.NewRating }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var a in approved)
        {
            ratings[a.ParticipantId] = a.NewRating;
        }

        return ratings;
    }

    public static Task<Dictionary<Guid, string>> OfCycleAsync(HrmDbContext db, Guid cycleId, CancellationToken ct) =>
        OfAsync(db, db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId), ct);

    /// <summary>What signed-off reviews suggest (PRF-09), read at the rating in force (R-3872). The caller has narrowed the reviews to what may be read; at most 1,000.</summary>
    public static async Task<IReadOnlyList<ReviewOutcome>> OutcomesAsync(HrmDbContext db, IQueryable<ReviewParticipant> participants, CancellationToken ct)
    {
        var rows = await (from p in participants
                          join c in db.Set<ReviewCycle>().AsNoTracking() on p.CycleId equals c.Id
                          join e in db.Set<Employment>().AsNoTracking() on p.EmploymentId equals e.Id
                          where p.SignedOffAt != null && p.FinalScore != null
                          orderby p.SignedOffAt, p.Id
                          select new { p, c, e.Status }).Take(1000).ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.p.Id).ToList();
        var inForce = await OfAsync(db, db.Set<ReviewParticipant>().AsNoTracking().Where(p => ids.Contains(p.Id)), ct).ConfigureAwait(false);
        var result = new List<ReviewOutcome>();
        foreach (var r in rows)
        {
            var bands = ReviewRules.ParseOutcomeRules(r.c.OutcomeRules?.RootElement).Bands ?? [];
            var score = r.p.FinalScore!.Value;
            var own = r.p.FinalRating ?? string.Empty;
            var rating = inForce.GetValueOrDefault(r.p.Id, own);
            var suggestion = ReviewRules.SuggestionInForce(score, own, rating, bands);
            var (eligible, reason) = ReviewRules.Eligibility(r.Status, suggestion);
            result.Add(new ReviewOutcome(r.p.Id, r.c.Id, r.p.CompanyId, r.p.EmploymentId, r.c.Name, own, score, suggestion, eligible, reason, r.p.SignedOffAt!.Value) { RatingInForce = rating });
        }

        return result;
    }
}
