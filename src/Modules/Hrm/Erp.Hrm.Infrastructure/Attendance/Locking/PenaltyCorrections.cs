using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>A deduction in force that a correction takes back or lowers: the row and the minutes left of it (0: nothing).</summary>
internal sealed record CorrectedPenalty(AttendancePenalty Penalty, int MinutesLeft);

/// <summary>
/// The lateness deductions of closed months after corrections (G7, B25, R-3760, R-3761; FR-HRM-ATT-13, FR-XM-26): reads the days, the corrections and the deductions of whole calendar months and asks
/// <see cref="LatenessCorrections"/>. The deduction's own row in a closed month never changes; what is left of it follows from the corrections, so payroll (<c>RetroTrueUp</c>), leave (the approval of
/// the correction), the engine (open days of the same month) and the page say the same.
/// </summary>
internal static class PenaltyCorrections
{
    private static readonly string[] Decided = ["approved", "applied"];

    /// <summary>The corrected result of each date between two days: the newest decided adjustment of the date (each starts from the one before it, S1.31).</summary>
    public static async Task<Dictionary<DateOnly, AdjustedDaySummary>> DaysAsync(HrmDbContext db, Guid employmentId, DateOnly first, DateOnly last, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var decided = await db.Set<AttendanceAdjustment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.FromDate <= last && a.ToDate >= first && Decided.Contains(a.Status))
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Select(a => a.NewSummary).ToListAsync(ct).ConfigureAwait(false);
        var corrected = new Dictionary<DateOnly, AdjustedDaySummary>();
        foreach (var (date, day) in decided.SelectMany(AttendanceLockRules.FromJson))
        {
            if (date >= first && date <= last)
            {
                corrected[date] = day;
            }
        }

        return corrected;
    }

    /// <summary>
    /// The deductions in force in the calendar months of the days given that corrections take back or lower; <paramref name="also"/> puts a correction not decided yet on top (the page shows what it
    /// would give back). None without a correction.
    /// </summary>
    public static async Task<List<CorrectedPenalty>> LeftAsync(
        HrmDbContext db, Guid employmentId, DateOnly from, DateOnly to, IEnumerable<(DateOnly Date, AdjustedDaySummary Day)>? also, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var first = LatenessAndOvertime.Month(from).First;
        var last = LatenessAndOvertime.Month(to).Last;
        var corrected = await DaysAsync(db, employmentId, first, last, ct).ConfigureAwait(false);
        foreach (var (date, day) in also ?? [])
        {
            corrected[date] = day;
        }

        if (corrected.Count == 0)
        {
            return [];
        }

        var penalties = await db.Set<AttendancePenalty>().AsNoTracking().Where(p => p.EmploymentId == employmentId && p.WorkDate >= first && p.WorkDate <= last && p.Status == "applied")
            .OrderBy(p => p.WorkDate).ThenBy(p => p.Kind).ToListAsync(ct).ConfigureAwait(false);
        if (penalties.Count == 0)
        {
            return [];
        }

        var recorded = await RecordedAsync(db, employmentId, first, last, id => PolicyAsync(db, id, ct), ct).ConfigureAwait(false);
        var left = LatenessCorrections.Left(recorded, corrected, penalties.Select(p => new AppliedPenalty(p.Id, p.WorkDate, p.Kind, p.Minutes)));
        return [.. penalties.Where(p => left.ContainsKey(p.Id)).Select(p => new CorrectedPenalty(p, left[p.Id]))];
    }

    /// <summary>The recorded days between two dates as the lateness rule reads them, each with the rule of its own policy version.</summary>
    public static async Task<List<PenaltyDay>> RecordedAsync(HrmDbContext db, Guid employmentId, DateOnly first, DateOnly last, Func<Guid, Task<AttendancePolicy?>> policyOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(policyOf);
        var rows = await db.Set<AttendanceDay>().AsNoTracking()
            .Where(d => d.EmploymentId == employmentId && d.WorkDate >= first && d.WorkDate <= last && d.SupersededAt == null && d.PolicyVersionId != null)
            .Select(d => new { d.Id, d.WorkDate, d.PeriodId, d.PolicyVersionId, d.Result, d.LateMinutes, d.EarlyMinutes })
            .ToListAsync(ct).ConfigureAwait(false);
        var policies = new Dictionary<Guid, AttendancePolicy?>();
        var days = new List<PenaltyDay>(rows.Count);
        foreach (var r in rows)
        {
            if (!policies.TryGetValue(r.PolicyVersionId!.Value, out var policy))
            {
                policies[r.PolicyVersionId.Value] = policy = await policyOf(r.PolicyVersionId.Value).ConfigureAwait(false);
            }

            days.Add(new PenaltyDay(r.WorkDate, r.Id, r.PeriodId, r.PolicyVersionId.Value, r.Result, r.LateMinutes, r.EarlyMinutes, policy?.LatePenalty, policy?.EarlyPenalty));
        }

        return days;
    }

    /// <summary>The attendance policy of a stored version; null when the version cannot be read.</summary>
    public static async Task<AttendancePolicy?> PolicyAsync(HrmDbContext db, Guid versionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var parameters = await db.Set<PolicyVersion>().AsNoTracking().Where(v => v.Id == versionId).Select(v => v.Parameters).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return parameters is null ? null : AttendancePolicy.Read(parameters.RootElement);
    }
}
