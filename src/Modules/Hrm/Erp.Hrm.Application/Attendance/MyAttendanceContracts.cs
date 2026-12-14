using System.Globalization;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// The person's own attendance for the phone (slice S1.68a Build item 2; FR-HRM-MOB-41, MOB-42, ATT-56, ATT-63, ATT-79, MUX-09, R-1011): one month of day results with
/// the month's exceptions and correction requests in one answer, and one day with its punches, results, exceptions and requests. Read only: no business rule is added
/// (MOB-02, GHR-12). The employment is always the caller's own; another person's is "not found".
/// </summary>
public interface IMyAttendanceService
{
    /// <summary>The month <paramref name="month"/> (<c>yyyy-MM</c>, the company's current month when absent) of the caller's own employment.</summary>
    Task<PeopleResult> MonthAsync(Guid? employmentId, string? month, CancellationToken cancellationToken);

    /// <summary>One day of the caller's own employment: punches (never the network address), the current result, exceptions and requests of the day.</summary>
    Task<PeopleResult> DayAsync(Guid? employmentId, DateOnly workDate, CancellationToken cancellationToken);
}

/// <summary>The pure rules of the own-attendance reads (slice S1.68a): the month asked for and the flags a day carries. No number of its own.</summary>
public static class MyAttendanceRules
{
    public const string MonthInvalid = "errors.hrm.attendance.my.month_invalid";
    public const string MonthFuture = "errors.hrm.attendance.my.month_future";

    /// <summary>The month asked for: <c>yyyy-MM</c>, not after the company's current month; absent is the current month. Null when it is unreadable.</summary>
    public static (DateOnly First, DateOnly Last)? Month(string? month, DateOnly today)
    {
        DateOnly first;
        if (string.IsNullOrWhiteSpace(month))
        {
            first = new DateOnly(today.Year, today.Month, 1);
        }
        else if (!DateOnly.TryParseExact(month.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first))
        {
            return null;
        }

        return (first, first.AddMonths(1).AddDays(-1));
    }

    /// <summary>Whether the month starts after the company's current month (nothing can be there yet).</summary>
    public static bool IsFuture(DateOnly first, DateOnly today) => first > new DateOnly(today.Year, today.Month, 1);

    /// <summary>
    /// The flags of a day, in a fixed order the phone shows as chips with text and icon (MUX-05): <c>exception_open</c> when an exception of the day is open,
    /// <c>request_pending</c> when a correction request waits for a decision, <c>locked</c> when the day's attendance period is locked (FR-XM-26: a correction then goes
    /// to HR as an adjustment, never through the phone).
    /// </summary>
    public static IReadOnlyList<string> Flags(bool exceptionOpen, bool requestPending, bool locked)
    {
        var flags = new List<string>(3);
        if (exceptionOpen)
        {
            flags.Add("exception_open");
        }

        if (requestPending)
        {
            flags.Add("request_pending");
        }

        if (locked)
        {
            flags.Add("locked");
        }

        return flags;
    }
}
