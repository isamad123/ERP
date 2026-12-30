using System.Globalization;

namespace Erp.Hrm.Application.Relations;

/// <summary>One cell of a breakdown: the segment code (a unit, location or grade id as text) and the answers in it.</summary>
public sealed record SegmentCell(string Key, int Count);

/// <summary>The outcome of the minimum-group rule over the cells of one breakdown.</summary>
public sealed record ShapedCells(IReadOnlyList<SegmentCell> Shown, int Pooled, bool PoolShown, bool Suppressed);

/// <summary>
/// The pure rules of anonymous results (slice S1.72c instalment 2, R-1550, R-1552; FR-HRM-ERL-06, -07). The minimum group is a setting with no default: unset means no breakdown is
/// ever shown and the overall result is shown only from <see cref="SafeFloor"/> answers. A set value is never lower than <see cref="LowestSet"/>.
/// </summary>
public static class EngagementRules
{
    public const int SafeFloor = 10;
    public const int LowestSet = 3;
    public const int MaxQuestions = 50;
    public const int MaxOptions = 20;
    public const int MaxTitle = 200;
    public const int MaxBody = 20000;

    public static readonly string[] QuestionTypes = ["rating", "choice", "text"];
    public static readonly string[] SurveyKinds = ["pulse", "engagement", "exit"];

    /// <summary>The group size a result needs: the setting (never under <see cref="LowestSet"/>) or, when unset, the safe floor for the overall result.</summary>
    public static int OverallFloor(int configured) => configured <= 0 ? SafeFloor : Math.Max(configured, LowestSet);

    /// <summary>A breakdown is offered only when the minimum group is set.</summary>
    public static bool BreakdownAllowed(int configured) => configured > 0;

    /// <summary>
    /// The rule for the results of something already closed (X3, R-3351): the number that held when it closed stays, and a stricter one set later counts too. So the floor is the higher of the two,
    /// and a breakdown is offered only when a number was set then and is set now. <paramref name="atClose"/> is empty for what closed before this was kept: today's number holds.
    /// </summary>
    public static (int Floor, bool Breakdown) Kept(int? atClose, int today) =>
        (Math.Max(OverallFloor(atClose ?? today), OverallFloor(today)), BreakdownAllowed(atClose ?? today) && BreakdownAllowed(today));

    /// <summary>
    /// Shapes one breakdown. Cells at or above the floor are shown. Cells under it are pooled; the pool is shown only when it reaches the floor itself. When something is hidden
    /// and the pool is under the floor, the whole breakdown is suppressed: with the total shown, one hidden cell would otherwise be found by subtraction.
    /// </summary>
    public static ShapedCells Shape(IReadOnlyList<SegmentCell> cells, int configured)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (!BreakdownAllowed(configured))
        {
            return new ShapedCells([], 0, false, true);
        }

        var floor = OverallFloor(configured);
        var shown = cells.Where(c => c.Count >= floor).OrderBy(c => c.Key, StringComparer.Ordinal).ToList();
        var pooled = cells.Where(c => c.Count < floor && c.Count > 0).Sum(c => c.Count);
        if (pooled == 0)
        {
            return new ShapedCells(shown, 0, false, false);
        }

        return pooled >= floor ? new ShapedCells(shown, pooled, true, false) : new ShapedCells([], pooled, false, true);
    }

    /// <summary>The average of whole-number ratings as exact text with two places; empty when none.</summary>
    public static string? Average(IReadOnlyCollection<int> ratings)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        if (ratings.Count == 0)
        {
            return null;
        }

        var value = Math.Round(ratings.Sum(r => (decimal)r) / ratings.Count, 2, MidpointRounding.AwayFromZero);
        return value.ToString("0.00", CultureInfo.InvariantCulture);
    }

    /// <summary>Acceptance as a percentage with one decimal as exact text.</summary>
    public static string Percent(int part, int whole) =>
        (whole <= 0 ? 0m : Math.Round(part * 100m / whole, 1, MidpointRounding.AwayFromZero)).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>The day an anonymous row is stamped with: the start of the UTC day, never a time of day (R-1550).</summary>
    public static DateTimeOffset DayStamp(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    /// <summary>Whether a reminder is due: the interval is set, at least that many days have passed since the last (or since the start), and it has not reached five.</summary>
    public static bool ReminderDue(int intervalDays, DateOnly today, DateOnly? last, DateOnly since, int sent, int maxReminders = 5) =>
        intervalDays > 0 && sent < maxReminders && today.DayNumber - (last ?? since).DayNumber >= intervalDays;
}
