using System.Globalization;

namespace Erp.Hrm.Application.Timesheets;

/// <summary>The days of one timesheet: seven, or fewer in the week after a company changed its first day of the week (R-2726).</summary>
public sealed record TimesheetWeek(DateOnly Start, DateOnly End)
{
    public bool Holds(DateOnly day) => day >= Start && day <= End;
}

/// <summary>What makes an entry of a week the same entry: its day, project, task and billable mark.</summary>
public sealed record TimesheetKey(DateOnly Date, Guid ProjectId, Guid? TaskId, bool Billable);

/// <summary>Where hours stand, whatever their billable mark: a correction may change the mark of hours on a project that has closed since (R-2797).</summary>
public sealed record TimesheetPlace(DateOnly Date, Guid ProjectId, Guid? TaskId);

/// <summary>A project as the checks need it: whether it is open, its days, whether this person may book on it, and which of its tasks are open.</summary>
public sealed record TimesheetProjectFacts(bool IsOpen, DateOnly? FirstDay, DateOnly? LastDay, bool MayBook, IReadOnlyDictionary<Guid, bool> Tasks);

/// <summary>
/// Everything a week is judged by. <paramref name="Standing"/> are the hours that already stand in this week, in the draft or in the approved version it corrects: they may stay or be reduced
/// although the project has closed since (R-2729). <paramref name="Approved"/> are the minutes per day of the approved version a correction starts from: a day or week above a limit set since may
/// stay or shrink, not grow (R-2797). A limit of null is not set (R-2727).
/// </summary>
public sealed record TimesheetFrame(
    TimesheetWeek Week,
    DateOnly OpenFrom,
    DateOnly? OpenTo,
    DateOnly Today,
    int? DayLimitMinutes,
    int? WeekLimitMinutes,
    bool Submit,
    bool Correction,
    IReadOnlyDictionary<Guid, TimesheetProjectFacts> Projects,
    IReadOnlyDictionary<TimesheetPlace, int> Standing,
    IReadOnlyDictionary<DateOnly, int> Approved);

/// <summary>
/// The pure rules of project timesheets (slice S1.90, FR-HRM-ATT-22, R-2726 to R-2729, R-2734): the week a day belongs to, the checks of the hours entered, and the billable share. Every answer is a
/// localization key; no limit is built in, except that a day has 24 hours.
/// </summary>
public static class TimesheetRules
{
    private const string K = "errors.hrm.timesheet.";
    public const string Required = "errors.data.required";
    public const string Off = K + "off";
    public const string NoEmployment = K + "no_employment";
    public const string Waiting = K + "waiting";
    public const string Locked = K + "locked";
    public const string NotApproved = K + "not_approved";
    public const string CorrectionOpen = K + "correction_open";
    public const string NotCorrection = K + "not_correction";
    public const string UseWithdraw = K + "use_withdraw";
    public const string DayOutside = K + "day_outside";
    public const string DayClosed = K + "day_closed";
    public const string MinutesInvalid = K + "minutes_invalid";
    public const string Duplicate = K + "duplicate";
    public const string ProjectUnknown = K + "project_unknown";
    public const string ProjectClosed = K + "project_closed";
    public const string ProjectDay = K + "project_day";
    public const string ProjectNotYours = K + "project_not_yours";
    public const string TaskUnknown = K + "task_unknown";
    public const string TaskClosed = K + "task_closed";
    public const string TextTooLong = K + "text_too_long";
    public const string TooMany = K + "too_many";
    public const string DayFull = K + "day_full";
    public const string DayLimit = K + "day_limit";
    public const string WeekLimit = K + "week_limit";
    public const string NotYet = K + "not_yet";
    public const string Empty = K + "empty";
    public const string MembersTooMany = K + "members_too_many";
    public const string MemberUnknown = K + "member_unknown";
    public const string RangeInvalid = K + "range_invalid";
    public const string GroupUnknown = K + "group_unknown";
    public const string ReportTooLarge = K + "report_too_large";
    public const string ListsFixed = K + "lists_fixed";
    public const string PersonLeft = K + "person_left";
    public const string DayInvalid = "errors.data.invalid_request";

    public static IReadOnlyList<string> Keys { get; } =
        [Off, NoEmployment, Waiting, Locked, NotApproved, CorrectionOpen, NotCorrection, UseWithdraw, DayOutside, DayClosed, MinutesInvalid, Duplicate, ProjectUnknown, ProjectClosed, ProjectDay,
         ProjectNotYours, TaskUnknown, TaskClosed, TextTooLong, TooMany, DayFull, DayLimit, WeekLimit, NotYet, Empty, MembersTooMany, MemberUnknown, RangeInvalid, GroupUnknown, ReportTooLarge, ListsFixed, PersonLeft];

    public const int MinutesADay = 1440;
    public const int TextLength = 500;

    /// <summary>A guard of the server, far above any real week: seven days with seventy rows.</summary>
    public const int MostEntries = 500;

    public const int MostMembers = 500;

    /// <summary>The longest period one report covers.</summary>
    public const int MostReportDays = 366;

    /// <summary>
    /// The week that holds the day. A stored week that holds it is the answer; else the week by the company's first day of the week, cut where a stored week already has some of its days
    /// (the company changed the setting), so no day belongs to two weeks (R-2726).
    /// </summary>
    public static TimesheetWeek WeekOf(DateOnly day, DayOfWeek first, IEnumerable<TimesheetWeek> stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var start = day.AddDays(-(((int)day.DayOfWeek - (int)first + 7) % 7));
        var end = start.AddDays(6);
        foreach (var week in stored)
        {
            if (week.Holds(day))
            {
                return week;
            }

            if (week.End < day && week.End >= start)
            {
                start = week.End.AddDays(1);
            }
            else if (week.Start > day && week.Start <= end)
            {
                end = week.Start.AddDays(-1);
            }
        }

        return new TimesheetWeek(start, end);
    }

    /// <summary>A day a week can be worked out for; an address may hold any day of the calendar, the first and the last one included (R-2798).</summary>
    public static bool Known(DateOnly day) => day.Year is >= 1900 and <= 2199;

    public static DayOfWeek FirstDay(string? setting) =>
        Enum.TryParse<DayOfWeek>(setting, ignoreCase: true, out var day) && Enum.IsDefined(day) ? day : DayOfWeek.Monday;

    /// <summary>A limit in hours as minutes; 0 or less is "not set".</summary>
    public static int? Limit(int hours) => hours > 0 ? hours * 60 : null;

    /// <summary>The problems of the hours entered: <c>entries[i].field</c>, <c>days.yyyy-MM-dd</c> or <c>week</c>, each with its key. Empty: the week may be saved (or sent).</summary>
    public static IReadOnlyDictionary<string, string[]> Check(IReadOnlyList<TimesheetEntryInput?> entries, TimesheetFrame frame)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(frame);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (entries.Count > MostEntries)
        {
            errors["week"] = [TooMany];
            return errors;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is null)
            {
                errors[$"entries[{i}]"] = [Required];
            }
        }

        return errors.Count > 0 ? errors : CheckAll([.. entries.Select(e => e!)], frame);
    }

    private static Dictionary<string, string[]> CheckAll(List<TimesheetEntryInput> entries, TimesheetFrame frame)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var places = entries.Where(e => e is { Date: not null, ProjectId: not null }).GroupBy(PlaceOf).ToDictionary(g => g.Key, g => g.Sum(e => (long)(e.Minutes ?? 0)));
        var seen = new HashSet<TimesheetKey>();
        for (var i = 0; i < entries.Count; i++)
        {
            var (field, key) = CheckOne(entries[i], frame, seen, places);
            if (key is not null)
            {
                errors[$"entries[{i}].{field}"] = [key];
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        foreach (var day in entries.GroupBy(e => e.Date!.Value))
        {
            var minutes = day.Sum(e => e.Minutes!.Value);
            var problem = minutes > MinutesADay ? DayFull : minutes > frame.DayLimitMinutes && minutes > frame.Approved.GetValueOrDefault(day.Key) ? DayLimit : frame.Submit && day.Key > frame.Today ? NotYet : null;
            if (problem is not null)
            {
                errors[DayField(day.Key)] = [problem];
            }
        }

        var week = entries.Sum(e => e.Minutes!.Value);
        if (week > frame.WeekLimitMinutes && week > frame.Approved.Values.Sum())
        {
            errors["week"] = [WeekLimit];
        }
        else if (frame.Submit && entries.Count == 0 && !frame.Correction)
        {
            errors["week"] = [Empty];
        }

        return errors;
    }

    public static string DayField(DateOnly day) => "days." + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The billable part of the hours as a fraction with four decimals; null when there are no hours.</summary>
    public static decimal? Share(long billable, long total) => total == 0 ? null : decimal.Round((decimal)billable / total, 4, MidpointRounding.ToEven);

    /// <summary>Minutes as hours with two decimals, for files (R-2734: the minutes stand beside them).</summary>
    public static decimal Hours(long minutes) => decimal.Round(minutes / 60m, 2, MidpointRounding.ToEven);

    private static TimesheetPlace PlaceOf(TimesheetEntryInput e) => new(e.Date!.Value, e.ProjectId!.Value, e.TaskId);

    private static (string Field, string? Key) CheckOne(TimesheetEntryInput e, TimesheetFrame frame, HashSet<TimesheetKey> seen, Dictionary<TimesheetPlace, long> places)
    {
        if (e.Date is not { } date)
        {
            return ("date", Required);
        }

        if (!frame.Week.Holds(date))
        {
            return ("date", DayOutside);
        }

        if (date < frame.OpenFrom || date > frame.OpenTo)
        {
            return ("date", DayClosed);
        }

        if (e.Minutes is not (>= 1 and <= MinutesADay))
        {
            return ("minutes", e.Minutes is null ? Required : MinutesInvalid);
        }

        if (e.Note?.Trim().Length > TextLength)
        {
            return ("note", TextTooLong);
        }

        if (e.ProjectId is not { } projectId)
        {
            return ("projectId", Required);
        }

        if (!frame.Projects.TryGetValue(projectId, out var project))
        {
            return ("projectId", ProjectUnknown);
        }

        var open = true;
        if (e.TaskId is { } task && !project.Tasks.TryGetValue(task, out open))
        {
            return ("taskId", TaskUnknown);
        }

        if (!seen.Add(new TimesheetKey(date, projectId, e.TaskId, e.Billable == true)))
        {
            return ("projectId", Duplicate);
        }

        if (places[PlaceOf(e)] <= frame.Standing.GetValueOrDefault(PlaceOf(e)))
        {
            return ("projectId", null);
        }

        return !project.IsOpen ? ("projectId", ProjectClosed)
            : !project.MayBook ? ("projectId", ProjectNotYours)
            : date < project.FirstDay || date > project.LastDay ? ("projectId", ProjectDay)
            : !open ? ("taskId", TaskClosed)
            : ("projectId", null);
    }
}
