using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Payroll.Stages;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// The check before a tax certificate is made (S1.83b, R-2144; FR-HRM-CPL-05): the tax it would show, the year to date stored with the last result of the year, must be the income tax the year's results that
/// count deducted, elections and separate-rate tax included. It is not when runs were worked out side by side before the lock compared them (R-2129), or when an earlier month was reversed and paid again after
/// the last one was worked out. The taxable income can be out of date with no tax to show it, so for anybody with a lock or a reversal since then the last result's facts are compared as the lock compares them
/// (<see cref="YearToDateAtLock"/>), another employment's results of the same month either way. No certificate is made for such a person: nothing here decides which figure is right.
/// </summary>
internal static class CertificateTaxCheck
{
    private const int Batch = 500;

    private sealed record Row(Guid EmploymentId, Guid RunId, bool TaxDiffers);

    /// <summary>
    /// The employments (all with a final result in the company and tax year, or those of <paramref name="only"/>) whose figures differ. The engine counts a person hired again in the same company with the
    /// earlier employment, so its results of earlier months count here too, and one of the same month either way (it depends on which of the two was final first).
    /// </summary>
    public static async Task<HashSet<Guid>> DifferingAsync(HrmDbContext db, Guid companyId, int taxYear, IReadOnlyCollection<Guid>? only, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ids = only?.ToArray();
        var rows = await db.Database.SqlQuery<Row>($"""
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
            reversed as (
                select e.person_id, v.reversed_at from hrm.pay_result_reversals v
                join hrm.pay_results r on r.id = v.result_id
                join hrm.employments e on e.id = r.employment_id
                where r.company_id = {companyId} and r.tax_year = {taxYear}),
            taxed as (select c.*, coalesce(d.tax, 0) as tax from counted c left join deducted d on d.id = c.id),
            last as (select distinct on (employment_id) * from taxed order by employment_id, start_date desc, locked_at desc nulls last, updated_at desc)
            select q."EmploymentId", q."RunId", q."TaxDiffers" from (
            select l.employment_id as "EmploymentId", l.pay_run_id as "RunId",
                   l.tax_ytd <> coalesce(sum(t.tax) filter (where t.employment_id = l.employment_id or t.start_date < l.start_date), 0)
                   and l.tax_ytd <> coalesce(sum(t.tax) filter (where t.employment_id = l.employment_id or t.start_date < l.start_date
                                                                       or (t.pay_period_id = l.pay_period_id and t.pay_run_id <> l.pay_run_id)), 0) as "TaxDiffers",
                   coalesce(bool_or(t.id <> l.id and t.locked_at >= l.updated_at), false) or l.person_id in (select r.person_id from reversed r where r.reversed_at >= l.updated_at) as later
            from last l
            join taxed t on t.person_id = l.person_id
            where {ids}::uuid[] is null or l.employment_id = any({ids})
            group by l.employment_id, l.person_id, l.id, l.pay_run_id, l.tax_ytd, l.updated_at) q
            where q."TaxDiffers" or q.later
            """).ToListAsync(ct).ConfigureAwait(false);
        var differing = rows.Where(r => r.TaxDiffers).Select(r => r.EmploymentId).ToHashSet();
        foreach (var group in rows.Where(r => !r.TaxDiffers).GroupBy(r => r.RunId))
        {
            var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == group.Key, ct).ConfigureAwait(false);
            foreach (var batch in group.Select(r => r.EmploymentId).Order().Chunk(Batch))
            {
                var worked = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == group.Key && batch.Contains(e.EmploymentId)).ToListAsync(ct).ConfigureAwait(false);
                differing.UnionWith(await YearToDateAtLock.ChangedAsync(db, run, worked, ct, otherEmploymentEitherWay: true).ConfigureAwait(false));
            }
        }

        return differing;
    }
}
