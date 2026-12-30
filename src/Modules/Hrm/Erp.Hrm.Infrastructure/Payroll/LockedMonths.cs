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
    /// regular run locked after it is settled and is not named again; one that was locked again since is, and so is every month that acceptance did not name (review S1.87 M1).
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
        var accepted = (await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                               join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                               where people.Contains(e.EmploymentId) && e.PayRunId != run.Id && r.Kind == PayRunKinds.Regular && Final.Contains(r.Status)
                                   && e.ValidationFlags.Contains(PayFlags.AcceptedPrefix + PayFlags.LockedMonthUnpaid)
                               select new { e.EmploymentId, e.PayRunId, e.ValidationFlags }).ToListAsync(ct).ConfigureAwait(false))
            .SelectMany(e => PayFlags.LockedMonthsOf(e.ValidationFlags), (e, month) => (Key: (e.EmploymentId, Month: month), e.PayRunId)).ToLookup(x => x.Key, x => x.PayRunId);
        if (accepted.Count == 0)
        {
            return months;
        }

        var locks = await RunLocks.AtAsync(db, [.. months.Select(m => m.RunId), .. accepted.SelectMany(a => a).Distinct()], ct).ConfigureAwait(false);
        return [.. months.Where(m => accepted[(m.EmploymentId, m.RunId)].Max(r => locks.GetValueOrDefault(r)) is not { } at || locks.GetValueOrDefault(m.RunId) is not { } locked || locked >= at)];
    }

    /// <summary>First and last day of the months named by the last validation (<see cref="PayFlags.LockedMonthsOf"/>), by the id of the month's run.</summary>
    public static async Task<Dictionary<Guid, (DateOnly Start, DateOnly End)>> DaysAsync(HrmDbContext db, IReadOnlyCollection<Guid> monthRunIds, CancellationToken ct) =>
        monthRunIds.Count == 0 ? [] : await (from r in db.Set<PayRun>().AsNoTracking()
                                             join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                                             where monthRunIds.Contains(r.Id)
                                             select new { r.Id, p.StartDate, p.EndDate }).ToDictionaryAsync(x => x.Id, x => (x.StartDate, x.EndDate), ct).ConfigureAwait(false);

    /// <summary>
    /// The months of the people named, oldest first. Three spans that overlap in pairs have a day in common. A month whose days in the group another run paid, also one of another pay group, is paid: named, it would be paid
    /// twice (R-2634).
    /// </summary>
    private static async Task<List<Month>> UnpaidAsync(HrmDbContext db, Guid[] employmentIds, bool salaried, CancellationToken ct) =>
        await db.Database.SqlQuery<Month>($"""
            select distinct a.employment_id as "EmploymentId", r.id as "RunId", p.start_date as "Start", p.end_date as "End"
            from hrm.employment_assignments a
            join hrm.pay_periods p on p.pay_group_id = a.pay_group_id and a.valid_from <= p.end_date and (a.valid_to is null or a.valid_to > p.start_date)
            join hrm.pay_runs r on r.pay_period_id = p.id and r.kind = {PayRunKinds.Regular} and r.status = any({Final})
            where a.employment_id = any({employmentIds})
              and (not {salaried} or exists (select 1 from hrm.compensation_assignments c where c.employment_id = a.employment_id
                    and c.valid_from <= p.end_date and (c.valid_to is null or c.valid_to > greatest(p.start_date, c.valid_from))
                    and (a.valid_to is null or c.valid_from < a.valid_to) and (c.valid_to is null or c.valid_to > a.valid_from)))
              and not exists (select 1 from hrm.pay_results x join hrm.pay_runs paid on paid.id = x.pay_run_id
                    where x.employment_id = a.employment_id and paid.pay_period_id = p.id and paid.status = any({Final}) and paid.kind = any({WholeMonth}))
              and not coalesce((select range_agg(daterange(m.period_start, m.period_end, '[]')) from hrm.pay_run_employees m join hrm.pay_runs other on other.id = m.pay_run_id
                    where m.employment_id = a.employment_id and m.status <> 'excluded' and other.status = any({Final}) and other.kind = any({WholeMonth})
                      and exists (select 1 from hrm.pay_results x where x.pay_run_id = m.pay_run_id and x.employment_id = m.employment_id))
                  @> daterange(greatest(a.valid_from, p.start_date), least(a.valid_to, p.end_date + 1), '[)'), false)
            order by p.end_date
            """).ToListAsync(ct).ConfigureAwait(false);
}
