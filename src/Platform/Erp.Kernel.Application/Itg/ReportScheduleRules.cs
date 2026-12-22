using System.Globalization;

namespace Erp.Kernel.Application.Itg;

/// <summary>Pure rules of scheduled report delivery (slice S1.74b2, FR-ADM-OPS-10): the times of a schedule and the checks of its fields. No clock, no database.</summary>
public static class ReportScheduleRules
{
    public static IReadOnlyList<string> Frequencies { get; } = ["daily", "weekly", "monthly"];

    public const int MaxRecipients = 50;

    public static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>The problem of the timing fields, or null when they are usable: frequency, HH:mm, a weekday 1 to 7 for weekly, a day 1 to 28 for monthly.</summary>
    public static string? TimingProblem(string frequency, string runTime, int? weekday, int? monthDay) =>
        !Frequencies.Contains(frequency, StringComparer.Ordinal) ? "frequency"
        : !TryParseTime(runTime, out _) ? "run_time"
        : frequency == "weekly" && weekday is not (>= 1 and <= 7) ? "weekday"
        : frequency == "monthly" && monthDay is not (>= 1 and <= 28) ? "month_day"
        : null;

    /// <summary>
    /// The first run time strictly after <paramref name="after"/> in the schedule's own time zone (the wall-clock time of the day; a time that does not exist on a clock-change day runs one hour later,
    /// an ambiguous one runs at its first occurrence), as a UTC instant.
    /// </summary>
    public static DateTimeOffset NextRun(string frequency, string runTime, int? weekday, int? monthDay, TimeZoneInfo zone, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(zone);
        _ = TryParseTime(runTime, out var time);
        var local = TimeZoneInfo.ConvertTime(after, zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        for (var i = 0; i < 400; i++)
        {
            var candidateDay = day.AddDays(i);
            var fits = frequency switch
            {
                "daily" => true,
                "weekly" => (int)candidateDay.DayOfWeek == (weekday!.Value % 7),
                _ => candidateDay.Day == monthDay!.Value,
            };
            if (!fits)
            {
                continue;
            }

            var wall = candidateDay.ToDateTime(time);
            if (zone.IsInvalidTime(wall))
            {
                wall = wall.AddHours(1);
            }

            var instant = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
            if (instant > after)
            {
                return instant.ToUniversalTime();
            }
        }

        throw new InvalidOperationException("No run time found within a year.");
    }

    /// <summary>The state after a run: a failed run counts one more failure, a delivered one starts the count again; Pause says the schedule must stop.</summary>
    public static (int Failures, bool Pause) AfterRun(int failures, bool succeeded, int pauseAfter) =>
        succeeded ? (0, false) : (failures + 1, failures + 1 >= pauseAfter);
}
