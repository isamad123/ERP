using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// The check before a tax certificate is made (S1.83b, R-2144; FR-HRM-CPL-05): the tax it would show, the year to date stored with the last result of the year, must be the income tax the year's results that
/// count deducted, elections and separate-rate tax included. It is not when runs were worked out side by side before the lock compared them (R-2129), or when an earlier month was reversed and paid again after
/// the last one was worked out. No certificate is made for such a person: nothing here decides which figure is right.
/// </summary>
internal static class CertificateTaxCheck
{
    /// <summary>
    /// The employments (all with a final result in the company and tax year, or those of <paramref name="only"/>) whose figures differ. The engine counts a person hired again in the same company with the
    /// earlier employment, so its results of earlier months count here too, and one of the same month either way (it depends on which of the two was final first).
    /// </summary>
    public static async Task<HashSet<Guid>> DifferingAsync(HrmDbContext db, Guid companyId, int taxYear, IReadOnlyCollection<Guid>? only, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ids = only?.ToArray();
        return [.. await db.Database.SqlQuery<Guid>($"""
            with runs as (
                select x.id, (select max((e ->> 'at')::timestamptz) from jsonb_array_elements(x.stage_log) e where e ->> 'stage' = 'locked') as locked_at
                from hrm.pay_runs x where x.company_id = {companyId}),
            counted as (
                select r.id, r.employment_id, e.person_id, r.pay_run_id, r.pay_period_id, r.tax_ytd, r.updated_at, p.start_date, p.end_date, k.locked_at
                from hrm.pay_results r
                join hrm.pay_runs run on run.id = r.pay_run_id
                join runs k on k.id = r.pay_run_id
                join hrm.pay_periods p on p.id = r.pay_period_id
                join hrm.employments e on e.id = r.employment_id
                where r.company_id = {companyId} and r.tax_year = {taxYear} and run.status in ('locked', 'paid', 'posted', 'closed') and run.kind not in ('held_release', 'early_salary')
                  and not exists (select 1 from hrm.pay_result_reversals v where v.result_id = r.id)
                  and ({ids}::uuid[] is null or e.person_id in (select x.person_id from hrm.employments x where x.id = any({ids})))),
            flagged as (
                select d.pay_period_id, k.id as component_id
                from (select distinct pay_period_id, end_date from counted) d
                cross join hrm.pay_components k
                where k.kind = 'deduction'
                  and (select v.statutory_flags ->> 'income_tax' from hrm.pay_component_versions v
                       where v.component_id = k.id and v.valid_from <= d.end_date and (v.valid_to is null or v.valid_to > d.end_date)
                       order by v.valid_from desc limit 1) = 'true'),
            deducted as (
                select c.id, sum(l.amount) as tax from counted c
                join flagged f on f.pay_period_id = c.pay_period_id
                join hrm.pay_result_lines l on l.result_id = c.id and l.component_id = f.component_id
                group by c.id),
            taxed as (select c.*, coalesce(d.tax, 0) as tax from counted c left join deducted d on d.id = c.id),
            last as (select distinct on (employment_id) * from taxed order by employment_id, start_date desc, locked_at desc nulls last, updated_at desc)
            select l.employment_id as "Value" from last l
            join taxed t on t.person_id = l.person_id
            where {ids}::uuid[] is null or l.employment_id = any({ids})
            group by l.employment_id, l.tax_ytd
            having l.tax_ytd <> coalesce(sum(t.tax) filter (where t.employment_id = l.employment_id or t.start_date < l.start_date), 0)
               and l.tax_ytd <> coalesce(sum(t.tax) filter (where t.employment_id = l.employment_id or t.start_date < l.start_date
                                                                    or (t.pay_period_id = l.pay_period_id and t.pay_run_id <> l.pay_run_id)), 0)
            """).ToListAsync(ct).ConfigureAwait(false)];
    }
}
