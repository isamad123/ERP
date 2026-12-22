
namespace Erp.Hrm.Application.Attendance;

/// <summary>A Hijri (Islamic) calendar date.</summary>
public readonly record struct HijriDate(int Year, int Month, int Day);

/// <summary>
/// The Hijri date shown beside a holiday (slice S1.28b Build item 6, FR-HRM-ATT-15, ruling Q4): the .NET Umm al-Qura calendar, moved by the
/// company's correction of -1, 0 or +1 day for the moon sighting. For display only: a Hijri date never decides pay or attendance.
/// </summary>
public static class HijriDates
{
    /// <summary>The Hijri month Ramzan (Ramadan) is.</summary>
    public const int Ramadan = 9;

    /// <summary>The methods of the setting <c>hrm.att.hijri_method</c> (FR-KRN-LOC-03, R-1707): Umm al-Qura (the default) and the tabular civil calendar.</summary>
    public const string UmmAlQura = "umm_al_qura";

    public const string Tabular = "tabular";

    private static readonly System.Globalization.UmAlQuraCalendar Calendar = new();

    private static readonly System.Globalization.HijriCalendar TabularCalendar = new();

    private static readonly DateOnly First = DateOnly.FromDateTime(Calendar.MinSupportedDateTime);

    private static readonly DateOnly Last = DateOnly.FromDateTime(Calendar.MaxSupportedDateTime);

    /// <summary>The Hijri date of a Gregorian day moved by <paramref name="offsetDays"/>; null when the calendar does not cover it (1900 to 2077).</summary>
    public static HijriDate? Of(DateOnly date, int offsetDays = 0, string? method = null)
    {
        var moved = date.AddDays(offsetDays);
        if (moved < First || moved > Last)
        {
            return null;
        }

        var at = moved.ToDateTime(TimeOnly.MinValue);
        System.Globalization.Calendar used = method == Tabular ? TabularCalendar : Calendar;
        return new HijriDate(used.GetYear(at), used.GetMonth(at), used.GetDayOfMonth(at));
    }

    /// <summary>True when the offset is one the setting allows.</summary>
    public static bool ValidOffset(int offsetDays) => offsetDays is >= -1 and <= 1;
}
