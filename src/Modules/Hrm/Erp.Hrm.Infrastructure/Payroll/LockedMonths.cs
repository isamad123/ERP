using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Pay periods whose regular run is locked although the employee was in the pay group and no run paid them that month (hired, or put in the group, after the lock). Arrears are worked out only for people with a
/// result (S1.39a), so a salary given for such a month pays nothing for it and somebody has to be told (review S1.86 M7; the gap in payroll itself is R-2421).
/// </summary>
internal static class LockedMonths
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>Runs that pay a month in full: a leaver's month is paid by the final settlement, a reversed one by the correction.</summary>
    private static readonly string[] WholeMonth = [PayRunKinds.Regular, PayRunKinds.FinalSettlement, PayRunKinds.Correction];

    /// <summary>The last day of the latest such period, or null.</summary>
    public static async Task<DateOnly?> WithoutResultAsync(HrmDbContext db, Guid employmentId, CancellationToken ct) =>
        await (from r in db.Set<PayRun>().AsNoTracking()
               join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
               where r.Kind == PayRunKinds.Regular && Final.Contains(r.Status)
                   && db.Set<EmploymentAssignment>().Any(a => a.EmploymentId == employmentId && a.PayGroupId == p.PayGroupId && a.ValidFrom <= p.EndDate && (a.ValidTo == null || a.ValidTo > p.StartDate))
                   && !(from x in db.Set<PayResult>()
                        join paid in db.Set<PayRun>() on x.PayRunId equals paid.Id
                        where x.EmploymentId == employmentId && paid.PayPeriodId == p.Id && Final.Contains(paid.Status) && WholeMonth.Contains(paid.Kind)
                        select x.Id).Any()
               select (DateOnly?)p.EndDate).MaxAsync(ct).ConfigureAwait(false);
}
