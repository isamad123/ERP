using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Stages;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Pay periods whose regular run is locked although the employee was in the pay group and no run paid them that month (hired, or put in the group, after the lock). Arrears are worked out only for people with a
/// result (S1.39a), so a salary given for such a month pays nothing for it and somebody has to be told: the salary form (review S1.86 M7) and the validation of every later regular run (S1.87, R-2547). Working the
/// month out by itself is R-2421.
/// </summary>
internal static class LockedMonths
{
    /// <summary>One month payroll locked without the employee.</summary>
    public sealed record Month(Guid EmploymentId, Guid RunId, DateOnly Start, DateOnly End);

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>Runs that pay a month in full: a leaver's month is paid by the final settlement, a reversed one by the correction.</summary>
    private static readonly string[] WholeMonth = [PayRunKinds.Regular, PayRunKinds.FinalSettlement, PayRunKinds.Correction];

    /// <summary>The last day of the latest such period, whatever the salary says (the form asks before there is one), or null.</summary>
    public static async Task<DateOnly?> WithoutResultAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        (await UnpaidAsync(db, [employmentId], salaried: false, ct).ConfigureAwait(false)).Max(m => (DateOnly?)m.End);

    /// <summary>
    /// The months the validation of a regular run names (R-2547): a salary covered a day of the month on which the employee was in its pay group, and no run paid them. A month somebody accepted with a reason in a
    /// regular run locked after it is settled and is not named again; one that was locked again since is.
    /// </summary>
    public static async Task<List<Month>> ToNameAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.Regular || employmentIds.Count == 0)
        {
            return [];
        }

        var months = (await UnpaidAsync(db, [.. employmentIds], salaried: true, ct).ConfigureAwait(false)).Where(m => m.RunId != run.Id).ToList();
        if (months.Count == 0)
        {
            return months;
        }

        var people = months.Select(m => m.EmploymentId).Distinct().ToList();
        var accepted = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                              join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                              where people.Contains(e.EmploymentId) && e.PayRunId != run.Id && r.Kind == PayRunKinds.Regular && Final.Contains(r.Status)
                                  && e.ValidationFlags.Contains(PayFlags.AcceptedPrefix + PayFlags.LockedMonthUnpaid)
                              select new { e.EmploymentId, e.PayRunId }).ToListAsync(ct).ConfigureAwait(false);
        if (accepted.Count == 0)
        {
            return months;
        }

        var locks = await RunLocks.AtAsync(db, [.. months.Select(m => m.RunId), .. accepted.Select(a => a.PayRunId)], ct).ConfigureAwait(false);
        var settled = accepted.GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => g.Max(a => locks.GetValueOrDefault(a.PayRunId)));
        return [.. months.Where(m => settled.GetValueOrDefault(m.EmploymentId) is not { } at || locks.GetValueOrDefault(m.RunId) is not { } locked || locked >= at)];
    }

    /// <summary>The months of the people named, oldest first. Three spans that overlap in pairs have a day in common.</summary>
    private static async Task<List<Month>> UnpaidAsync(HrmDbContext db, Guid[] employmentIds, bool salaried, CancellationToken ct) =>
        await db.Database.SqlQuery<Month>($"""
            select distinct a.employment_id as "EmploymentId", r.id as "RunId", p.start_date as "Start", p.end_date as "End"
            from hrm.employment_assignments a
            join hrm.pay_periods p on p.pay_group_id = a.pay_group_id and a.valid_from <= p.end_date and (a.valid_to is null or a.valid_to > p.start_date)
            join hrm.pay_runs r on r.pay_period_id = p.id and r.kind = {PayRunKinds.Regular} and r.status = any({Final})
            where a.employment_id = any({employmentIds})
              and (not {salaried} or exists (select 1 from hrm.compensation_assignments c where c.employment_id = a.employment_id
                    and c.valid_from <= p.end_date and (c.valid_to is null or c.valid_to > p.start_date)
                    and (a.valid_to is null or c.valid_from < a.valid_to) and (c.valid_to is null or c.valid_to > a.valid_from)))
              and not exists (select 1 from hrm.pay_results x join hrm.pay_runs paid on paid.id = x.pay_run_id
                    where x.employment_id = a.employment_id and paid.pay_period_id = p.id and paid.status = any({Final}) and paid.kind = any({WholeMonth}))
            order by p.end_date
            """).ToListAsync(ct).ConfigureAwait(false);
}
