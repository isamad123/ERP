using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// Applies the leave restrictions (slice S1.73b; FR-HRM-LVE-09, R-1271 to R-1273) to a request the planner is working out. A restriction covers the people its applies rule names (the S1.23a
/// attribute rule, evaluated on the first taken day; an empty rule covers everyone of the company) and the leave types it names by code (none named: every type). A blackout refuses the
/// first taken day inside it. A team maximum counts the other people who report to the requester's line manager on that day (the manager in force on that day) and hold leave
/// (waiting or approved, the types the restriction names, the request being changed left out); a requester with no manager has no team, so no maximum applies to them. The answer is a
/// refusal with its facts, never a silent change; a request already saved is not re-checked when a restriction is added later.
/// </summary>
internal sealed class LeaveRestrictionChecker(HrmDbContext db, IOrgStructure org)
{
    public async Task<LeaveRestrictionRefusal?> CheckAsync(Employment e, LeaveType type, IReadOnlyList<DateOnly> taken, Guid? self, Guid? modifies, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(taken);
        if (taken.Count == 0)
        {
            return null;
        }

        var first = taken.Min();
        var last = taken.Max();
        var rows = await db.Set<LeaveRestriction>().AsNoTracking()
            .Where(r => r.CompanyId == e.CompanyId && r.IsActive && !r.IsDeleted && r.FromDate <= last && r.ToDate >= first)
            .OrderBy(r => r.FromDate).ThenBy(r => r.Code).ToListAsync(ct).ConfigureAwait(false);
        rows = [.. rows.Where(r => r.LeaveTypes is null || r.LeaveTypes.Length == 0 || r.LeaveTypes.Contains(type.Code, StringComparer.OrdinalIgnoreCase))];
        if (rows.Count == 0)
        {
            return null;
        }

        var who = await PolicyAttributeReader.OneAsync(db, e.Id, first, ct).ConfigureAwait(false);
        if (who is null)
        {
            return null;
        }

        var parsed = rows.Select(r => (Row: r, Rule: PolicyRules.Parse(r.AppliesRule.RootElement, PolicyRules.Attributes).Rule)).Where(r => r.Rule is not null).ToList();
        var roots = parsed.SelectMany(r => PolicyRules.SubtreeRoots(r.Rule!)).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, first, ct).ConfigureAwait(false);
        var covering = parsed.Where(r => PolicyRules.Evaluate(r.Rule!, who, subtrees).Met).Select(r => r.Row).ToList();
        if (covering.Count == 0)
        {
            return null;
        }

        var views = covering.ToDictionary(r => r.Id, r => new LeaveRestrictionView(r.Code, r.Kind, r.FromDate, r.ToDate, r.MaxPeople, r.Reason));
        if (LeaveRestrictionChecks.Blackout(views.Values, taken) is { } blackout)
        {
            return blackout;
        }

        foreach (var restriction in covering.Where(r => r.Kind == LeaveRestrictionChecks.KindMaxConcurrent))
        {
            foreach (var day in taken.Where(d => d >= restriction.FromDate && d <= restriction.ToDate).Order())
            {
                var away = await OthersAwayAsync(e, restriction, day, self, modifies, ct).ConfigureAwait(false);
                if (LeaveRestrictionChecks.TeamFull(views[restriction.Id], day, away) is { } full)
                {
                    return full;
                }
            }
        }

        return null;
    }

    private async Task<int> OthersAwayAsync(Employment e, LeaveRestriction restriction, DateOnly day, Guid? self, Guid? modifies, CancellationToken ct)
    {
        var manager = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == e.Id && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day)).Select(a => a.ManagerEmploymentId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (manager is null)
        {
            return 0;
        }

        var team = db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.CompanyId == e.CompanyId && a.ManagerEmploymentId == manager && a.EmploymentId != e.Id && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .Select(a => a.EmploymentId);
        var codes = restriction.LeaveTypes is { Length: > 0 } listed ? listed.Select(c => c.ToLowerInvariant()).ToArray() : null;
        var query = from d in db.Set<LeaveRequestDay>().AsNoTracking()
                    join r in db.Set<LeaveRequest>().AsNoTracking() on d.LeaveRequestId equals r.Id
                    join t in db.Set<LeaveType>().AsNoTracking() on r.LeaveTypeId equals t.Id
                    where d.LeaveDate == day && d.Quantity > 0m && LeaveRequestPlanner.Holding.Contains(d.RequestStatus) && team.Contains(d.EmploymentId)
                        && (self == null || r.Id != self) && (modifies == null || r.Id != modifies) && (codes == null || codes.Contains(t.Code.ToLowerInvariant()))
                    select d.EmploymentId;
        return await query.Distinct().CountAsync(ct).ConfigureAwait(false);
    }
}
