using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>What <see cref="PayGroupMoveRules"/> needs from the database: the days runs already cover, and the pay group of the job details over time (R-2632).</summary>
internal static class PaidMonths
{
    /// <summary>The days on or after <paramref name="firstDay"/> that regular and final-settlement runs cover: the rows of the exclusion constraint <c>ex_pay_run_employees_employment_id_period</c>.</summary>
    public static async Task<List<PaidDays>> ReadAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, DateOnly firstDay, CancellationToken ct) =>
        await (from e in db.Set<PayRunEmployee>().AsNoTracking()
               join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
               where employmentIds.Contains(e.EmploymentId) && (e.RunKind == PayRunKinds.Regular || e.RunKind == PayRunKinds.FinalSettlement) && e.RunStatus != "cancelled" && e.PeriodEnd >= firstDay
               select new PaidDays(e.EmploymentId, e.PeriodStart, e.PeriodEnd, r.PayGroupId)).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The first possible day of a planned change of one employment, or null when it is possible as asked.</summary>
    public static async Task<DateOnly?> FirstPossibleAsync(HrmDbContext db, Guid employmentId, IReadOnlyList<EmploymentAssignment> stored, IReadOnlyList<PlannedRow> planned, CancellationToken ct) =>
        planned.Count == 0 ? null : PayGroupMoveRules.FirstPossible(Spans(stored), Spans(planned), await ReadAsync(db, [employmentId], planned[0].ValidFrom, ct).ConfigureAwait(false));

    public static List<PayGroupSpan> Spans(IReadOnlyList<EmploymentAssignment> rows) => [.. rows.Select(a => new PayGroupSpan(a.ValidFrom, a.ValidTo, a.PayGroupId))];

    public static List<PayGroupSpan> Spans(IReadOnlyList<PlannedRow> rows) =>
        [.. rows.Select(p => new PayGroupSpan(p.ValidFrom, p.ValidTo, p.Values[AssignmentKeys.PayGroup] is { } group ? Guid.Parse(group.GetValue<string>()) : null))];
}
