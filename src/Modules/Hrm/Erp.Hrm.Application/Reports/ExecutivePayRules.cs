namespace Erp.Hrm.Application.Reports;

/// <summary>A finished (locked, paid, posted or closed) regular payroll run of a pay group with the days it paid.</summary>
public sealed record ExecutivePayRun(Guid Run, Guid Company, Guid PayGroup, DateOnly Start, DateOnly End, string Currency, DateTimeOffset CreatedAt);

/// <summary>The people of a pay group that has no finished regular payroll yet.</summary>
public sealed record ExecutiveUnpaidGroup(Guid Company, Guid PayGroup, long People);

/// <summary>
/// Which payrolls the pay totals of the executive dashboard add up (slice G33, R-3549; FR-HRM-WSP-33): the newest finished regular payroll of every pay group, nobody counted twice, and what is not in the
/// total. Pure: the salary right, the privacy pattern (<see cref="ExecutiveRules.Protect"/>) and the rule that currencies are never added stay with the caller.
/// </summary>
public static class ExecutivePayRules
{
    /// <summary>
    /// The newest finished run of every pay group. A pay group that nobody belongs to any more counts only when its run ends in the pay period of the company's newest one: people paid there last month and
    /// moved since are in it, a group left behind years ago is not.
    /// </summary>
    public static IReadOnlyList<ExecutivePayRun> Newest(IEnumerable<ExecutivePayRun> finished, IReadOnlySet<Guid> groupsInUse)
    {
        ArgumentNullException.ThrowIfNull(finished);
        ArgumentNullException.ThrowIfNull(groupsInUse);
        return [.. finished.GroupBy(r => r.Company).SelectMany(company =>
        {
            var newest = company.GroupBy(r => r.PayGroup).Select(g => g.OrderByDescending(r => r.End).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Run).First()).ToList();
            var last = newest.OrderByDescending(r => r.End).ThenBy(r => r.Start).First();
            return newest.Where(r => groupsInUse.Contains(r.PayGroup) || r.End >= last.Start);
        }).OrderBy(r => r.Company).ThenBy(r => r.End).ThenBy(r => r.PayGroup)];
    }

    /// <summary>The results to add up: one for each employment. Somebody who moved between pay groups can be in the newest run of both; the later one counts.</summary>
    public static IReadOnlyList<T> OncePerPerson<T>(IEnumerable<T> results, Func<T, Guid> employment, Func<T, ExecutivePayRun> run)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(employment);
        ArgumentNullException.ThrowIfNull(run);
        return [.. results.GroupBy(employment).Select(g => g.OrderByDescending(r => run(r).End).ThenByDescending(r => run(r).CreatedAt).ThenBy(r => run(r).Run).First())];
    }

    /// <summary>
    /// The pay groups to name as not yet paid, and how many more there are: a group of fewer people than the floor is counted, never named, so that its first payroll cannot be read off the change of the total.
    /// </summary>
    public static (IReadOnlyList<ExecutiveUnpaidGroup> Named, int Smaller) Unpaid(IEnumerable<ExecutiveUnpaidGroup> groups, int floor)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var all = groups.Where(g => g.People > 0).ToList();
        var named = all.Where(g => g.People >= floor).OrderByDescending(g => g.People).ThenBy(g => g.PayGroup).ToList();
        return (named, all.Count - named.Count);
    }
}
