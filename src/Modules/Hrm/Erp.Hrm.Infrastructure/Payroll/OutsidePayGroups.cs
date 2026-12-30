using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// People of a company who are employed on a day of a pay period and in no pay group on any day of it (slice G6, R-3284; FR-HRM-PAY-07, -29, -38). No run holds them, so nobody would tell the person who pays: the flags
/// list of a regular run, the check list before it and the headcount report name them. HR sees the same on the hire form and the employee page (R-2541). Somebody may be employed and not paid here: whoever may accept
/// warnings says so once, with a reason, in a run that is then locked, and the person is not named again until they have been in a pay group.
/// </summary>
internal static class OutsidePayGroups
{
    /// <summary>One person, and whether a salary covers a day of the period: then the missing pay group is almost certainly forgotten.</summary>
    public sealed record Person(Guid EmploymentId, string EmployeeNo, bool HasSalary, bool Accepted);

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The people a regular run names: nobody accepted for them yet, by employee number.</summary>
    public static async Task<List<Person>> ToNameAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => new { p.StartDate, p.EndDate }).FirstAsync(ct).ConfigureAwait(false);
        return [.. (await AllAsync(db, run.CompanyId, period.StartDate, period.EndDate, run.Id, ct).ConfigureAwait(false)).Where(p => !p.Accepted)];
    }

    /// <summary>Everybody employed in the period without a pay group, by employee number; accepted by a final regular run of the company, or by the run named.</summary>
    public static Task<List<Person>> AllAsync(HrmDbContext db, Guid companyId, DateOnly start, DateOnly end, Guid? runId, CancellationToken ct) =>
        db.Database.SqlQuery<Person>($"""
            with outside as (
                select e.id, e.employee_no
                from hrm.employments e
                where e.company_id = {companyId} and e.status <> 'cancelled' and e.joining_date <= {end} and (e.separation_date is null or e.separation_date >= {start})
                  and not exists (select 1 from hrm.employment_assignments a where a.employment_id = e.id and a.pay_group_id is not null
                                  and a.valid_from <= {end} and (a.valid_to is null or a.valid_to > {start}))
            ), accepted as (
                select person::uuid as employment_id, max(p.end_date) as until
                from hrm.pay_runs r
                join hrm.pay_periods p on p.id = r.pay_period_id
                cross join lateral jsonb_array_elements(case when jsonb_typeof(r.stage_log) = 'array' then r.stage_log end) entry
                cross join lateral jsonb_array_elements_text(entry -> 'employmentIds') person
                where r.company_id = {companyId} and r.kind = {PayRunKinds.Regular} and (r.status = any({Final}) or r.id = {runId})
                  and entry ->> 'stage' = 'flags_resolved' and entry ->> 'flag' = {PayFlags.NotInPayGroup}
                group by 1
            )
            select o.id as "EmploymentId", o.employee_no as "EmployeeNo",
                   exists (select 1 from hrm.compensation_assignments c where c.employment_id = o.id and c.valid_from <= {end} and (c.valid_to is null or c.valid_to > greatest({start}, c.valid_from))) as "HasSalary",
                   coalesce(not exists (select 1 from hrm.employment_assignments a where a.employment_id = o.id and a.pay_group_id is not null and (a.valid_to is null or a.valid_to > x.until) and a.valid_from <= {end}), false)
                       and x.employment_id is not null as "Accepted"
            from outside o
            left join accepted x on x.employment_id = o.id
            order by o.employee_no collate "C", o.id
            """).ToListAsync(ct);

    /// <summary>
    /// R-3493: the people of the company who are in a pay group on some days of the period and in none on others they are employed. A run holds them and names those days on their row
    /// (<see cref="PaySetupChecks.HasDaysWithoutPayGroup"/>); the check list asks before the run.
    /// </summary>
    public static Task<List<Guid>> PartlyAsync(HrmDbContext db, Guid companyId, DateOnly start, DateOnly end, CancellationToken ct) =>
        db.Database.SqlQuery<Guid>($"""
            select e.id as "Value"
            from hrm.employments e
            join hrm.employment_assignments a on a.employment_id = e.id and a.pay_group_id is not null and a.valid_from <= {end} and (a.valid_to is null or a.valid_to > {start})
            where e.company_id = {companyId} and e.status <> 'cancelled' and e.joining_date <= {end} and (e.separation_date is null or e.separation_date >= {start})
            group by e.id, e.joining_date, e.separation_date
            having not isempty(datemultirange(daterange(greatest(e.joining_date, {start}), least(e.separation_date, {end}), '[]')) - range_agg(daterange(a.valid_from, a.valid_to)))
            """).ToListAsync(ct);
}
