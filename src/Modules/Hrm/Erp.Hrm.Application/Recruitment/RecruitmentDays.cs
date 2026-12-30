namespace Erp.Hrm.Application.Recruitment;

/// <summary>
/// The days people type in recruitment, as days of the company's own calendar (G15, R-3532; FR-HRM-REC-02, -10): a job or an offer that ends on 10 January ends when that day ends in the company's
/// time zone, and a stored moment is shown as the day it falls on there. Pure; the zone is the setting <c>org.time_zone</c>.
/// </summary>
public static class RecruitmentDays
{
    /// <summary>The moment the day begins. Where the clocks skip midnight the day begins an hour later.</summary>
    public static DateTimeOffset Start(DateOnly day, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>The last second of the day.</summary>
    public static DateTimeOffset End(DateOnly day, TimeZoneInfo zone) => Start(day.AddDays(1), zone).AddSeconds(-1);

    /// <summary>The day a moment falls on.</summary>
    public static DateOnly Of(DateTimeOffset moment, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, zone).DateTime);

    public static DateOnly? Of(DateTimeOffset? moment, TimeZoneInfo zone) => moment is { } m ? Of(m, zone) : null;
}

/// <summary>For whom a job is (G15, R-3530; FR-HRM-REC-15): everybody, the company's own people, or own people first and everybody from a day on.</summary>
public static class PostingAudience
{
    public const string Everybody = "public";
    public const string OwnPeople = "internal";
    public const string OwnPeopleFirst = "internal_first";

    public static readonly string[] All = [Everybody, OwnPeople, OwnPeopleFirst];

    public static string Of(bool internalOnly, DateTimeOffset? publicFrom) => !internalOnly ? Everybody : publicFrom is null ? OwnPeople : OwnPeopleFirst;

    /// <summary>Whether the careers page may show the job at <paramref name="now"/>; its status and dates are judged beside this.</summary>
    public static bool IsPublic(bool internalOnly, DateTimeOffset? publicFrom, DateTimeOffset now) => !internalOnly || publicFrom <= now;

    /// <summary>Since when the careers page may show it, for a reader from outside: a job first shown to own people is as new to the public as its public day.</summary>
    public static DateTimeOffset? Since(DateTimeOffset? publishedAt, DateTimeOffset? publicFrom) => publicFrom > publishedAt ? publicFrom : publishedAt;
}
