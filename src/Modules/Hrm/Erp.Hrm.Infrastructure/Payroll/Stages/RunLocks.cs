using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// When pay runs were locked (S1.83b, R-2149), read from the newest <c>locked</c> entry of their stage logs (a reopened run is locked again). Of a month with several runs the result of the one locked last holds
/// the year to date of the others: the lock sends a run back that does not (R-2129). A run without such an entry comes first.
/// </summary>
internal static class RunLocks
{
    private sealed record Row(Guid Id, DateTimeOffset? At);

    public static async Task<Dictionary<Guid, DateTimeOffset?>> AtAsync(HrmDbContext db, IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ids = runIds.Distinct().ToArray();
        return (await db.Database.SqlQuery<Row>($"""
            select r.id as "Id", (select max((e ->> 'at')::timestamptz) from jsonb_array_elements(r.stage_log) e where e ->> 'stage' = 'locked') as "At"
            from hrm.pay_runs r where r.id = any({ids})
            """).ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.At);
    }

    /// <summary>The final runs of the company's tax year in periods that start before the day, in the order they were locked.</summary>
    public static async Task<List<Guid>> OrderAsync(HrmDbContext db, Guid companyId, int taxYear, DateOnly before, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Database.SqlQuery<Guid>($"""
            select r.id as "Value" from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id
            where r.company_id = {companyId} and p.tax_year = {taxYear} and p.start_date < {before} and r.status in ('locked', 'paid', 'posted', 'closed')
            order by (select max((e ->> 'at')::timestamptz) from jsonb_array_elements(r.stage_log) e where e ->> 'stage' = 'locked') nulls first, r.snapshot_taken_at nulls first, r.id
            """).ToListAsync(ct).ConfigureAwait(false);
    }
}
