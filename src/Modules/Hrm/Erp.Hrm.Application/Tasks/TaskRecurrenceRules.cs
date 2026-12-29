using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Tasks;

/// <summary>A rule of a task that repeats (FR-HRM-TFA-08; G11): from a template, for the people of <paramref name="Assignees"/>, on the chosen days.</summary>
public sealed record TaskRecurrenceWrite(
    Guid? CompanyId,
    string? TemplateCode,
    IReadOnlyList<TaskAssigneeWrite>? Assignees,
    string? Frequency,
    IReadOnlyList<int>? Weekdays,
    int? MonthDay,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    int? DueAfterDays,
    string? DueTime,
    string? ReviewerRule,
    Guid? AssignedSiteId,
    JsonElement? Custom,
    long? RowVersion);

public sealed record TaskRecurrenceStop(long? RowVersion);

/// <summary>The tasks that repeat (FR-HRM-TFA-08; G11): rules a task maker sets up, and the making of one day's task with that person's rights.</summary>
public interface ITaskRecurrenceService
{
    Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>A new rule, or a change of the caller's own; the task it would make today is tried out and rolled back, so a refusal is told now.</summary>
    Task<PeopleResult> SaveAsync(Guid? id, TaskRecurrenceWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> StopAsync(Guid id, TaskRecurrenceStop request, CancellationToken cancellationToken);

    /// <summary>Makes and assigns the task of one day, once; the caller is the owner of the rule (the job runs as that person).</summary>
    Task RunAsync(Guid recurrenceId, DateOnly day, CancellationToken cancellationToken);
}

/// <summary>Which days a rule makes a task on (pure; R-3296). Weekdays are 0 (Sunday) to 6; a month shorter than the day takes its last day.</summary>
public static class TaskRecurrenceRules
{
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";

    public static IReadOnlyList<string> Frequencies { get; } = [Daily, Weekly, Monthly];

    /// <summary>The first day on or after <paramref name="from"/> the rule makes a task, or null when it has ended.</summary>
    public static DateOnly? Next(string frequency, IReadOnlyCollection<int> weekdays, int? monthDay, DateOnly from, DateOnly? endsOn)
    {
        ArgumentNullException.ThrowIfNull(weekdays);
        DateOnly? day = frequency switch
        {
            Daily => from,
            Weekly => Enumerable.Range(0, 7).Select(i => (DateOnly?)from.AddDays(i)).FirstOrDefault(d => weekdays.Contains((int)d!.Value.DayOfWeek)),
            Monthly when monthDay is { } n => InMonth(from.Year, from.Month, n) is var first && first >= from ? first : InMonth(from.AddMonths(1).Year, from.AddMonths(1).Month, n),
            _ => null,
        };
        return day is { } found && (endsOn is null || found <= endsOn) ? found : null;
    }

    /// <summary>The latest due day from <paramref name="next"/> up to <paramref name="today"/>: days missed while nothing ran are not made up (R-3297).</summary>
    public static DateOnly Latest(string frequency, IReadOnlyCollection<int> weekdays, int? monthDay, DateOnly next, DateOnly today, DateOnly? endsOn)
    {
        var day = next;
        while (Next(frequency, weekdays, monthDay, day.AddDays(1), endsOn) is { } later && later <= today)
        {
            day = later;
        }

        return day;
    }

    /// <summary>The company time of day of <c>HH:mm</c>, or null.</summary>
    public static TimeOnly? Time(string? text) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    private static DateOnly InMonth(int year, int month, int day) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
}
