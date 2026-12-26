using System.Globalization;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// What a company set aside for somebody who has moved to another company with the service carried over (S1.83e, R-2379; FR-XM-30): the new company owes the whole from then on, so the old one releases its
/// balances with one closing movement each and tells Finance, as the final settlement does for a leaver (R-2145). A move without the service releases nothing. Whether the two companies settle the earlier
/// years between them is not specified and left to the payroll practitioner.
/// </summary>
internal static class MovedLiability
{
    /// <summary>The <c>basis.status</c> of the rows a move released a balance with: no accrual of their month, for the move may come before the month's payroll.</summary>
    public const string MovedStatus = "moved";

    /// <summary>
    /// Brings the balances to zero in the caller's transaction, once: a repeat finds nothing to release. <paramref name="leaveSettled"/>: every day of leave has moved, was paid out or lapsed; while a type
    /// still waits (for HR's mapping, for a year end) the days are owed here and the leave keeps its balance. Dated in the pay period of the last day, or in the newest one of the balance when that is later.
    /// </summary>
    public static async Task<int> ReleaseAsync(HrmDbContext db, Employment employment, DateOnly lastDay, bool leaveSettled, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(employment);
        await LiabilityRows.LockAsync(db, [employment.Id], ct).ConfigureAwait(false);
        var own = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                         join p in db.Set<PayPeriod>().AsNoTracking() on a.PayGroupId equals (Guid?)p.PayGroupId
                         where a.EmploymentId == employment.Id && a.ValidFrom <= lastDay && (a.ValidTo == null || a.ValidTo > lastDay) && p.StartDate <= lastDay && p.EndDate >= lastDay
                         select p).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var released = 0;
        foreach (var kind in LiabilityService.Kinds.Where(k => leaveSettled || k != LiabilityRules.KindLeaveEncashment))
        {
            var periods = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                                 join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                                 where a.EmploymentId == employment.Id && a.Kind == kind
                                 select p).Distinct().ToListAsync(ct).ConfigureAwait(false);
            if (periods.Count == 0)
            {
                continue; // nothing was ever set aside
            }

            var period = periods.Concat(own is null ? [] : [own]).OrderByDescending(p => p.EndDate).ThenByDescending(p => p.Id == own?.Id).First();
            var groupCurrency = await LiabilityRows.PayGroupCurrencyAsync(db, period.PayGroupId, ct).ConfigureAwait(false);
            var basis = new { status = MovedStatus, amount = 0m, asOf = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), detail = "moved to another company with the service" };
            var written = await LiabilityRows.SetAsync(db, period, employment.Id, kind, 0m, null, groupCurrency, basis, preview: false, now, actor, ct).ConfigureAwait(false);
            if (written.Step == LiabilityStep.Skip || written.Movement == 0m)
            {
                continue;
            }

            LiabilityRows.Publish(db, period, [(kind, written)], now, actor);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            released++;
        }

        return released;
    }
}
