using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.Entitlements;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The last day of an account (<c>iam.users.access_valid_to</c>; S1.94b, R-3110): the day itself still counts, on the customer's date (<c>org.time_zone</c>). From the next day the account is
/// refused everywhere a disabled one is: at sign-in and its steps, at a refresh, on every request of a browser or a phone, and nothing runs, is decided or is sent for the person where a
/// disabled account is left out (<see cref="OpenSql"/>). None of this waits for the daily job
/// <see cref="AccountEndJob"/>, which then disables the account, unless a phone of the person came first (<see cref="UserDisabling.AfterLastDayAsync"/>).
/// </summary>
internal static class AccountEnd
{
    public const string Ended = "errors.user.access_ended";
    public const string OwnDate = "errors.user.own_access_date";
    public const string LimitNeedsDay = "errors.user.leaver_needs_last_day";

    private static async Task<TimeZoneInfo> ZoneAsync(NpgsqlConnection c, NpgsqlTransaction? tx, DateTimeOffset now, CancellationToken ct) =>
        LicenceStates.Zone(await CustomerLicence.TimeZoneAsync(c, tx, DateOnly.FromDateTime(now.UtcDateTime), ct).ConfigureAwait(false));

    /// <summary>
    /// The SQL test "this account counts": its last day is not over and it is not the limited sign-in of somebody who left (gap part G24, R-3861: nobody waits for, asks or tells a leaver), for statements that ask the status of a person; <paramref name="user"/> is the alias of <c>iam.users</c>,
    /// <paramref name="today"/> the parameter with the customer's date (<see cref="TodayAsync"/>). The date is worked out here and never in the statement: the customer's time zone may have a
    /// name the database does not know (R-3180).
    /// </summary>
    public static string OpenSql(string user, string today) => $"({DaySql(user, today)} and {user}.access_limit is null)";

    /// <summary>The last day of the account alone: the person can still sign in, limited or not.</summary>
    public static string DaySql(string user, string today) => $"({user}.access_valid_to is null or {user}.access_valid_to >= {today}::date)";

    /// <summary>The customer's date now.</summary>
    public static async Task<DateOnly> TodayAsync(NpgsqlConnection c, NpgsqlTransaction? tx, DateTimeOffset now, CancellationToken ct) =>
        LicenceStates.Today(now, await ZoneAsync(c, tx, now, ct).ConfigureAwait(false));

    public static async Task<bool> HasPassedAsync(NpgsqlConnection c, NpgsqlTransaction? tx, UserAccount account, DateTimeOffset now, CancellationToken ct) =>
        account.AccessValidTo is { } last && last < await TodayAsync(c, tx, now, ct).ConfigureAwait(false);

    /// <summary>The moment the last day is over (an access token expires then at the latest), or null without a date.</summary>
    public static async Task<DateTimeOffset?> MomentAsync(NpgsqlConnection c, NpgsqlTransaction? tx, UserAccount account, DateTimeOffset now, CancellationToken ct) =>
        account.AccessValidTo is { } last && last < DateOnly.MaxValue ? Moment(last, await ZoneAsync(c, tx, now, ct).ConfigureAwait(false)) : null;

    /// <summary>Midnight after the day in the zone; where the clocks skip that midnight, the first moment after it.</summary>
    internal static DateTimeOffset Moment(DateOnly last, TimeZoneInfo zone)
    {
        var midnight = last.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(midnight))
        {
            midnight = midnight.AddMinutes(15);
        }

        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).ToUniversalTime();
    }
}
