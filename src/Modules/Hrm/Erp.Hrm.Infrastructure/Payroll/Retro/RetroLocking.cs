using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>
/// The retroactive adjustments a run paid, at its lock and at its reopen (slice S1.39a Build item 2; FR-HRM-PAY-16, -33, FR-XM-05, FR-XM-06, FR-XM-26). The adjustments a
/// result used are the <c>retro</c> items of the employee's stored snapshot (what the calculation read). At the lock, in the lock's transaction, every one of them must
/// still be pending (none applied by another run or cancelled since the calculation) and each becomes applied, naming the run, once (database rule
/// <c>hrm.tg_retro_adjustments_apply_once</c>); an approved attendance adjustment whose difference this run paid becomes applied with it (S1.31). A reopen lets the
/// run's adjustments go (pending again; the run is no longer locked when it does), so the recalculation reads them again and the next lock applies them again. Only
/// the employees with an arrears line are read, so a run without retroactive pay costs one query.
/// </summary>
internal static class RetroLocking
{
    /// <summary>The adjustments the run's results used: (adjustment id) per employment, from the stored snapshots of the employees that have an arrears line.</summary>
    public static async Task<List<Guid>> UsedAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        // The employees with an arrears line, and those with a pending adjustment (review S1.39a finding 7: adjustments that cancel out leave no line, yet were read).
        var withLines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                               join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                               where r.PayRunId == runId && l.PeriodStart != null
                               select r.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var withPending = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                                 where e.PayRunId == runId && db.Set<RetroAdjustment>().Any(a => a.EmploymentId == e.EmploymentId && a.Status == "pending")
                                 select e.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var employees = withLines.Union(withPending).ToList();
        if (employees.Count == 0)
        {
            return [];
        }

        var snapshots = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && employees.Contains(e.EmploymentId) && e.Status != "excluded")
            .Select(e => e.Snapshot).ToListAsync(ct).ConfigureAwait(false);
        var used = new List<Guid>();
        foreach (var stored in snapshots)
        {
            var snapshot = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(stored));
            used.AddRange(snapshot.Inputs.Where(i => i.Provider == RetroCodes.Provider && i.SourceId is not null).Select(i => i.SourceId!.Value));
        }

        return [.. used.Distinct().Order()];
    }

    /// <summary>
    /// How many of the adjustments the results used are no longer pending (applied by another run, or cancelled, since the calculation): the lock then sends the run
    /// back to be calculated again (cause <c>retro_changed</c>). Taken for update, so two runs locking together never apply one adjustment twice.
    /// </summary>
    public static async Task<int> ChangedAsync(HrmDbContext db, IReadOnlyList<Guid> used, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(used);
        if (used.Count == 0)
        {
            return 0;
        }

        var rows = await db.Set<RetroAdjustment>().FromSqlInterpolated($"select * from hrm.retro_adjustments where id = any({used.ToArray()}) order by id for update")
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return used.Count - rows.Count(r => r.Status == "pending");
    }

    /// <summary>Marks the adjustments applied in the locked run, and the approved attendance adjustments whose difference they carry. In the lock's transaction, after the run is locked.</summary>
    public static async Task ApplyAsync(HrmDbContext db, Guid runId, IReadOnlyList<Guid> used, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(used);
        if (used.Count == 0)
        {
            return;
        }

        var rows = await db.Set<RetroAdjustment>().Where(a => used.Contains(a.Id)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            row.Status = "applied";
            row.AppliedInRunId = runId;
            EmploymentApplier.Bump(row, now, by);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var causes = rows.Where(r => r.CauseType == RetroRules.Causes.AttendanceAdjustment && r.CauseId is not null).Select(r => r.CauseId!.Value).Distinct().ToList();
        if (causes.Count == 0)
        {
            return;
        }

        foreach (var adjustment in await db.Set<AttendanceAdjustment>().Where(a => causes.Contains(a.Id) && a.Status == "approved").ToListAsync(ct).ConfigureAwait(false))
        {
            adjustment.Status = "applied";
            adjustment.AppliedInRunId = runId;
            adjustment.StatusHistory = AttendanceLockRules.Append(adjustment.StatusHistory, AttendanceLockRules.HistoryEntry("applied", now, by));
            EmploymentApplier.Bump(adjustment, now, by);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The lock works its own period out again for the employees whose facts may differ from what the run paid (review S1.39a findings 1 and 2), in the lock's
    /// transaction after the run is locked: those whose compensation or employment events were recorded after the run's first snapshot (a cause that came while the run was open: the consumer left the
    /// period to the run), those with a decided attendance adjustment of its calendar months, whenever it was decided (R-3817: the run reads the days and deductions as they were closed, so a correction
    /// approved before the calculation, when attendance was closed by hand, is not in it either), and those whose period already carries adjustments of an
    /// earlier lock of this run (reopened and calculated again with a fresh snapshot, it may pay a difference itself). The true-up writes only what is still owed
    /// (cause: the run), so an unchanged employee costs two calculations and writes nothing. A correction run works its period out again for everybody it pays (S1.83b, R-2143): it pays the attendance days
    /// as they were locked, so a day corrected between the reversal and the run lives only in its adjustment and is owed as a difference. Answers how many adjustments it wrote.
    /// </summary>
    public static async Task<int> TrueUpAtLockAsync(HrmDbContext db, PayRun run, IReadOnlyList<IStatutoryCalculator> calculators, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        var paid = db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id).Select(r => r.EmploymentId);
        var correction = run.Kind == PayRunKinds.Correction;
        var carried = correction
            ? await paid.Distinct().ToListAsync(ct).ConfigureAwait(false)
            : await db.Set<RetroAdjustment>().AsNoTracking().Where(a => a.OriginalRunId == run.Id && a.Status != "cancelled")
                .Select(a => a.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var changed = new List<Guid>();
        if (!correction && run.SnapshotTakenAt is { } taken)
        {
            changed.AddRange(await db.Set<CompensationAssignment>().AsNoTracking().Where(c => c.CreatedAt > taken && paid.Contains(c.EmploymentId))
                .Select(c => c.EmploymentId).ToListAsync(ct).ConfigureAwait(false));
            changed.AddRange(await db.Set<EmploymentEvent>().AsNoTracking().Where(x => x.UpdatedAt > taken && paid.Contains(x.EmploymentId))
                .Select(x => x.EmploymentId).ToListAsync(ct).ConfigureAwait(false));
        }

        if (!correction)
        {
            // A corrected day changes the lateness of its whole calendar month (G7, R-3760), so an adjustment of a neighbouring pay period of the same month counts too. Never ask when it was decided (R-3817).
            var period = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => new { p.StartDate, p.EndDate }).FirstAsync(ct).ConfigureAwait(false);
            var (monthStart, monthEnd) = (LatenessAndOvertime.Month(period.StartDate).First, LatenessAndOvertime.Month(period.EndDate).Last);
            changed.AddRange(await (from a in db.Set<AttendanceAdjustment>().AsNoTracking()
                                    where a.CompanyId == run.CompanyId && a.FromDate <= monthEnd && a.ToDate >= monthStart && (a.Status == "approved" || a.Status == "applied") && paid.Contains(a.EmploymentId)
                                    select a.EmploymentId).ToListAsync(ct).ConfigureAwait(false));
        }

        var trueUp = new RetroTrueUp(db, calculators);
        var written = 0;
        foreach (var employment in carried.Union(changed).Distinct().Order())
        {
            var outcome = await trueUp.RunAsync(employment, DateOnly.MinValue, run.PayPeriodId, new RetroCause(RetroRules.Causes.Lock, run.Id), by, now, write: true, adjust: null, ct,
                onlyRuns: correction ? null : [run.Id]).ConfigureAwait(false);
            written += outcome.Written;
        }

        return written;
    }

    /// <summary>The reopen of a run lets its adjustments go (pending again), after the run left <c>locked</c>, in the reopen's transaction. Answers how many.</summary>
    public static async Task<int> ReleaseAsync(HrmDbContext db, Guid runId, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await db.Set<RetroAdjustment>().Where(a => a.AppliedInRunId == runId && a.Status == "applied").ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            row.Status = "pending";
            row.AppliedInRunId = null;
            EmploymentApplier.Bump(row, now, by);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }
}
