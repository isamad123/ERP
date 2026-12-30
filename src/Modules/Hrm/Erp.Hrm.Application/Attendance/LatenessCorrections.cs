using Erp.Hrm.Contracts.Attendance;

namespace Erp.Hrm.Application.Attendance;

/// <summary>A lateness deduction in force, as recorded: its row, the day, the kind (<c>late</c>, <c>early</c>) and the minutes it was made for.</summary>
public sealed record AppliedPenalty(Guid Id, DateOnly Date, string Kind, int Minutes);

/// <summary>
/// What corrections of closed days leave of the lateness deductions of a calendar month (G7, B25, R-3760, R-3761; FR-HRM-ATT-13, FR-XM-26). The days of the month are counted again with the corrected
/// results in place of the recorded ones, by the same rule as the engine (<see cref="LatenessAndOvertime.Plan"/>). A deduction that is no longer due, or was waived, leaves nothing; one that stays due
/// leaves the smaller of its minutes and the corrected ones. A correction never adds a deduction and never makes one larger, and a waived day still counts among the late days of the month. Pure.
/// </summary>
public static class LatenessCorrections
{
    /// <summary>The recorded days with the corrected results put over them. A corrected day that was never worked out has no rule of its own; it only counts among the others.</summary>
    public static IReadOnlyList<PenaltyDay> Days(IEnumerable<PenaltyDay> recorded, IReadOnlyDictionary<DateOnly, AdjustedDaySummary> corrected)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(corrected);
        var days = recorded.Select(d => corrected.TryGetValue(d.Date, out var c) ? d with { Result = c.Result ?? d.Result, LateMinutes = c.LateMinutes, EarlyMinutes = c.EarlyMinutes } : d).ToList();
        var known = days.Select(d => d.Date).ToHashSet();
        days.AddRange(corrected.Where(c => !known.Contains(c.Key) && c.Value.Result is not null)
            .Select(c => new PenaltyDay(c.Key, Guid.Empty, Guid.Empty, Guid.Empty, c.Value.Result!, c.Value.LateMinutes, c.Value.EarlyMinutes, null, null)));
        return [.. days.OrderBy(d => d.Date)];
    }

    /// <summary>The deductions the engine keeps in the open days of a month with corrected closed days: those due with the recorded days and still due with the corrected ones (never one more).</summary>
    public static IReadOnlyList<PlannedPenalty> Due(IReadOnlyCollection<PenaltyDay> recorded, IReadOnlyDictionary<DateOnly, AdjustedDaySummary> corrected)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(corrected);
        var before = LatenessAndOvertime.Plan(recorded);
        if (corrected.Count == 0)
        {
            return before;
        }

        var known = before.Select(p => (p.Day.Date, p.Kind)).ToHashSet();
        return [.. LatenessAndOvertime.Plan(Days(recorded, corrected)).Where(p => known.Contains((p.Day.Date, p.Kind)))];
    }

    /// <summary>The minutes left of each deduction whose minutes a correction took down (0: nothing is left of it); the others are not named.</summary>
    public static IReadOnlyDictionary<Guid, int> Left(IEnumerable<PenaltyDay> recorded, IReadOnlyDictionary<DateOnly, AdjustedDaySummary> corrected, IEnumerable<AppliedPenalty> penalties)
    {
        ArgumentNullException.ThrowIfNull(penalties);
        var due = Days(recorded, corrected).GroupBy(d => LatenessAndOvertime.Month(d.Date).First).SelectMany(LatenessAndOvertime.Plan).ToDictionary(p => (p.Day.Date, p.Kind), p => p.Minutes);
        var left = new Dictionary<Guid, int>();
        foreach (var p in penalties)
        {
            var minutes = Waived(corrected.GetValueOrDefault(p.Date), p.Kind) ? 0 : Math.Min(p.Minutes, due.GetValueOrDefault((p.Date, p.Kind)));
            if (minutes < p.Minutes)
            {
                left[p.Id] = minutes;
            }
        }

        return left;
    }

    private static bool Waived(AdjustedDaySummary? day, string kind) => day is not null && (kind == LatenessAndOvertime.Early ? day.EarlyWaived : day.LateWaived);
}
