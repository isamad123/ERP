using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>What became of a recorded employment event: it still waits for its approval, it stands (in force or approved for its day), or it was refused, sent back or withdrawn.</summary>
internal enum EventStanding
{
    Waiting,
    Stands,
    Ended,
}

/// <summary>The standing of an event for something that goes with it, such as the pay of a promotion (G15, R-3572). A correction in force stands in the place of the event it replaced.</summary>
internal static class EventStandings
{
    public static async Task<EventStanding> OfAsync(HrmDbContext db, Guid eventId, CancellationToken ct)
    {
        var seen = new HashSet<Guid>();
        for (var id = eventId; seen.Add(id);)
        {
            var next = await db.Set<EmploymentEvent>().AsNoTracking().Where(e => e.CorrectsEventId == id && (e.Status == "approved" || e.Status == "effective")).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (next is { } correction)
            {
                id = correction;
                continue;
            }

            return await db.Set<EmploymentEvent>().AsNoTracking().Where(e => e.Id == id).Select(e => e.Status).FirstOrDefaultAsync(ct).ConfigureAwait(false) switch
            {
                "pending_approval" => EventStanding.Waiting,
                "approved" or "effective" => EventStanding.Stands,
                _ => EventStanding.Ended,
            };
        }

        return EventStanding.Ended;
    }
}
