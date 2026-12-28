using Erp.Hrm.Application.Leave;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// Leave that lapsed after somebody's last day (CR-230, R-3234; FR-XM-30, FR-XM-29). A move or a leaving recorded late finds that the nightly job has let leave lapse which was still there on the last
/// day, and which the move takes along or the settlement pays: without the lapse taken back the same days would leave the old account twice and it would end below zero.
/// </summary>
internal static class LeaveExpiries
{
    /// <summary>
    /// Reverses the lapses of the nightly job dated after <paramref name="lastDay"/>, each by one entry of its own date (FR-XM-06): for a move only those of leave that was there on the last day, because
    /// what came in later stays (R-3434). With <paramref name="onlyWhileNegative"/> only as many as the account
    /// of that leave year needs to stand at zero: a settlement may pay fewer days than there were, and what it does not pay stays lapsed. The caller holds the lock of the employment and type.
    /// </summary>
    public static async Task TakeBackAsync(HrmDbContext db, Guid employmentId, Guid leaveTypeId, int leaveYear, DateOnly lastDay, bool onlyWhileNegative, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var year = db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == employmentId && x.LeaveTypeId == leaveTypeId && x.LeaveYear == leaveYear);
        var lapsed = await year.Where(x => x.SourceType == LeaveLots.ExpirySource && x.EntryDate > lastDay && x.Quantity < 0m
                && (onlyWhileNegative || year.Any(lot => lot.Id == x.SourceId && lot.EntryDate <= lastDay)) && !db.Set<LeaveLedger>().Any(r => r.ReversesEntryId == x.Id))
            .OrderByDescending(x => x.EntryDate).ThenBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        var total = onlyWhileNegative && lapsed.Count > 0 ? await year.SumAsync(x => x.Quantity, ct).ConfigureAwait(false) : 0m;
        foreach (var x in lapsed)
        {
            if (onlyWhileNegative && total >= 0m)
            {
                return;
            }

            total -= x.Quantity;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into hrm.leave_ledger (id, company_id, employment_id, leave_type_id, leave_year, entry_date, kind, quantity, expires_on, source_type, source_id,
                                              policy_version_id, reverses_entry_id, reason, created_at, created_by)
                values ({Guid.CreateVersion7(now)}, {x.CompanyId}, {x.EmploymentId}, {x.LeaveTypeId}, {x.LeaveYear}, {x.EntryDate}, {x.Kind}, {-x.Quantity}, null, {LeaveLedgerStore.Reversal}, {x.Id},
                        null, {x.Id}, {x.Reason}, {now}, {actor})
                on conflict (source_type, source_id, kind, leave_type_id) where source_id is not null do nothing
                """, ct).ConfigureAwait(false);
        }
    }
}
