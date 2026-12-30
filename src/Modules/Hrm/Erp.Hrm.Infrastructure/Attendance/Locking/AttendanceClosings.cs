using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Attendance;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// The attendance and leave of one person closed by a final settlement (gap part G24, R-3859; FR-XM-26, FR-HRM-PAY-26, FR-HRM-ATT-17): from the start of the pay period up to the last working day, for this
/// person alone. It stands on the person's row of the run, so it ends with the run's cancellation and with nothing else: not with a reopening of the period, and a locked run is never cancelled
/// (FR-XM-05). Whoever asks whether a day is closed asks <see cref="IAttendancePeriodLock"/> or <see cref="AdjustmentPlanner.LockedPeriodOfAsync"/>, which know both kinds; the database's guards do too.
/// </summary>
internal sealed class AttendanceClosings(HrmDbContext db, IServiceProvider services, IClock clock)
{
    /// <summary>The closings that stand, of one person or of everybody.</summary>
    public static IQueryable<PayRunEmployee> Closed(HrmDbContext db, Guid? employmentId = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = db.Set<PayRunEmployee>().AsNoTracking().Where(c => c.AttendanceClosedThrough != null && c.RunStatus != "cancelled");
        return employmentId is { } one ? rows.Where(c => c.EmploymentId == one) : rows;
    }

    /// <summary>Whether a final settlement has closed all these days for this person.</summary>
    public static Task<bool> CoversAsync(HrmDbContext db, Guid employmentId, DateOnly from, DateOnly to, CancellationToken ct) =>
        Closed(db, employmentId).AnyAsync(c => c.PeriodStart <= from && c.AttendanceClosedThrough >= to, ct);

    /// <summary>
    /// Why the days this run closed for a person cannot be opened again, or null (R-3910, R-3911), asked in the caller's transaction before anything is cancelled. The months the days stand in are held, so an
    /// approval of a correction or a lock of the month waits for the caller, or is seen here. A locked month keeps the days closed whatever becomes of the run. A correction that waits or was approved is
    /// counted as a difference, and the opened days would be counted once more by the next run, so the days stay closed, as a month does (S1.31).
    /// </summary>
    public async Task<string?> OpenRefusalAsync(PayRunEmployee row, Guid actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.AttendanceClosedThrough is not { } through)
        {
            return null;
        }

        var ct = cancellationToken;
        foreach (var payPeriod in await PeriodsAsync(new AttendancePeriodQueries.Leaver(row.EmploymentId, through), row.PeriodStart, ct).ConfigureAwait(false))
        {
            var held = await AttendancePeriodQueries.TakeAsync(db, payPeriod, clock.UtcNow, actor, ct).ConfigureAwait(false);
            if (held.Status == "locked")
            {
                return MonthLocked;
            }
        }

        return await db.Set<AttendanceAdjustment>().AsNoTracking().AnyAsync(a => a.EmploymentId == row.EmploymentId && a.FromDate <= through && a.ToDate >= row.PeriodStart
            && (a.Status == "submitted" || a.Status == "approved" || a.Status == "applied"), ct).ConfigureAwait(false) ? CorrectionsOpen : null;
    }

    /// <summary>Whether a month the closed days stand in is locked for everybody: then cancelling the run opens nothing (R-3911).</summary>
    public async Task<bool> MonthLockedAsync(PayRunEmployee row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        var periods = row.AttendanceClosedThrough is { } through
            ? (await PeriodsAsync(new AttendancePeriodQueries.Leaver(row.EmploymentId, through), row.PeriodStart, cancellationToken).ConfigureAwait(false)).ConvertAll(p => p.Id)
            : [];
        return await db.Set<AttendancePeriod>().AsNoTracking().AnyAsync(p => periods.Contains(p.PayPeriodId) && p.Status == "locked", cancellationToken).ConfigureAwait(false);
    }

    public const string MonthLocked = "errors.hrm.settlement.attendance_month_locked";
    public const string CorrectionsOpen = "errors.hrm.settlement.attendance_corrections_open";

    /// <summary>
    /// Closes the days of the run's people, each up to the last working day, in a transaction of its own. What is unfinished of these days, their open exceptions and the requests that wait for a decision
    /// refuse it unless they are accepted, as at the lock of a period, and are counted in the answer; people closed already are not asked about again.
    /// </summary>
    public async Task<PeriodLockResult> CloseAsync(PayRun run, IReadOnlyList<AttendancePeriodQueries.Leaver> leavers, bool acceptOpenItems, Guid actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(leavers);
        var ct = cancellationToken;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var now = clock.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {run.Id} for update", ct).ConfigureAwait(false);
            var ids = leavers.Select(l => l.EmploymentId).ToList();
            var rows = await db.Set<PayRunEmployee>().Where(e => e.PayRunId == run.Id && ids.Contains(e.EmploymentId)).ToDictionaryAsync(e => e.EmploymentId, ct).ConfigureAwait(false);
            var (unprocessed, exceptions, waiting, blocked, closed) = (0, 0, 0, false, 0);
            AttendancePeriod? own = null;
            foreach (var leaver in leavers.Where(l => rows[l.EmploymentId].AttendanceClosedThrough is not { } through || through < l.Through))
            {
                var row = rows[leaver.EmploymentId];

                // The periods the person's days stand in, one for each pay group held in these days, always in the same order: taking a period waits for whoever writes a day of it, and every
                // later writer sees the closing (the guards of the database ask after they waited).
                foreach (var payPeriod in await PeriodsAsync(leaver, row.PeriodStart, ct).ConfigureAwait(false))
                {
                    var period = await AttendancePeriodQueries.TakeAsync(db, payPeriod, now, actor, ct).ConfigureAwait(false);
                    own = payPeriod.Id == run.PayPeriodId ? period : own;
                    if (period.Status == "locked")
                    {
                        continue; // what was open was accepted by whoever locked it
                    }

                    var (u, e, w) = await AttendancePeriodQueries.OpenItemsAsync(db, services, period, ct, leaver).ConfigureAwait(false);
                    (unprocessed, exceptions, waiting) = (unprocessed + u, exceptions + e, waiting + w);
                    blocked |= await AttendancePeriodQueries.BlocksOnLocationAsync(db, services, period, ct, leaver).ConfigureAwait(false);
                }

                row.AttendanceClosedThrough = leaver.Through;
                row.AttendanceClosedAt ??= now;
                row.AttendanceClosedBy = actor;
                EmploymentApplier.Bump(row, now, actor);
                closed++;
            }

            var refusal = (unprocessed > 0 || exceptions > 0 || waiting > 0) && !acceptOpenItems ? AttendancePeriodLocks.OpenItems : blocked ? AttendancePeriodLocks.LocationExceptionsOpen : null;
            if (refusal is null && closed > 0)
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            return new PeriodLockResult(refusal is not null ? PeriodLockOutcome.Refused : closed > 0 ? PeriodLockOutcome.Locked : PeriodLockOutcome.AlreadyLocked, own?.Id, refusal, unprocessed, exceptions, waiting);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the closed days again after the run was cancelled (the caller cancelled it in this transaction): they are worked out anew, with whatever arrived meanwhile (R-3860).
    /// </summary>
    public static void WorkOutAgain(HrmDbContext db, IEnumerable<PayRunEmployee> cancelled, DateTimeOffset now, Guid actor)
    {
        ArgumentNullException.ThrowIfNull(cancelled);
        foreach (var row in cancelled.Where(r => r.AttendanceClosedThrough is not null))
        {
            AttendanceReprocessing.Add(db, row.EmploymentId, row.PeriodStart, row.AttendanceClosedThrough!.Value, "period_reopened", now, actor);
        }
    }

    private async Task<List<PayPeriod>> PeriodsAsync(AttendancePeriodQueries.Leaver leaver, DateOnly start, CancellationToken ct)
    {
        var (employment, through) = (leaver.EmploymentId, leaver.Through);
        return await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                      join p in db.Set<PayPeriod>().AsNoTracking() on a.PayGroupId equals p.PayGroupId
                      where a.EmploymentId == employment && a.ValidFrom <= through && (a.ValidTo == null || a.ValidTo > start) && p.StartDate <= through && p.EndDate >= start
                            && a.ValidFrom <= p.EndDate && (a.ValidTo == null || a.ValidTo > p.StartDate)
                      select p).Distinct().OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
    }
}
