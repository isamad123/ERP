using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// Who stands below a user in the reporting line on a day, and how far (slice S1.81b, R-1949): the line manager of each person's assignment of that day, upwards or downwards. A circle in the
/// data ends the walk.
/// </summary>
internal sealed class TrailReporting(HrmDbContext db, Guid user)
{
    private const int Deepest = 50;

    /// <summary>The distance from the user to the employment: 1 for a direct report, 2 for a report of a report, null when the user is not above it.</summary>
    public async Task<int?> LevelAsync(Guid employment, DateOnly day, CancellationToken ct)
    {
        var (current, seen) = (employment, new HashSet<Guid> { employment });
        for (var level = 1; level <= Deepest; level++)
        {
            var id = current;
            var manager = await On(day).Where(a => a.EmploymentId == id && a.ManagerEmploymentId != null)
                .Join(db.Set<Employment>().AsNoTracking(), a => a.ManagerEmploymentId, m => m.Id, (a, m) => new { m.Id, m.UserRef, m.Status }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (manager is null || !seen.Add(manager.Id))
            {
                return null;
            }

            if (manager.UserRef == user && TrailRows.Working.Contains(manager.Status))
            {
                return level;
            }

            current = manager.Id;
        }

        return null;
    }

    /// <summary>The employments that report to the user, and all those below them (the direct reports included).</summary>
    public async Task<(IReadOnlyList<Guid> Direct, IReadOnlyList<Guid> Below)> PeopleAsync(DateOnly day, bool everybodyBelow, CancellationToken ct)
    {
        var own = await db.Set<Employment>().AsNoTracking().Where(m => m.UserRef == user && TrailRows.Working.Contains(m.Status)).Select(m => m.Id).ToListAsync(ct).ConfigureAwait(false);
        var direct = await ReportsAsync(own, day, ct).ConfigureAwait(false);
        var (all, level) = (new HashSet<Guid>(direct), direct);
        for (var depth = 1; everybodyBelow && level.Count > 0 && depth < Deepest; depth++)
        {
            level = [.. (await ReportsAsync(level, day, ct).ConfigureAwait(false)).Where(all.Add)];
        }

        return (direct, [.. all.Except(own)]);
    }

    private Task<List<Guid>> ReportsAsync(List<Guid> managers, DateOnly day, CancellationToken ct) =>
        managers.Count == 0 ? Task.FromResult(new List<Guid>())
            : On(day).Where(a => a.ManagerEmploymentId != null && managers.Contains(a.ManagerEmploymentId.Value)).Select(a => a.EmploymentId).Distinct().ToListAsync(ct);

    private IQueryable<EmploymentAssignment> On(DateOnly day) => db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day));
}
