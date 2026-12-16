namespace Erp.Hrm.Application.Leave;

/// <summary>A leave restriction as the rules see it (slice S1.73b; FR-HRM-LVE-09): its kind, days, the most people of one team and the reason shown to the person refused.</summary>
public sealed record LeaveRestrictionView(string Code, string Kind, DateOnly From, DateOnly To, int? MaxPeople, string? Reason);

/// <summary>A refusal by a leave restriction: the localization key and the facts shown with it (the restriction's code, the day, the maximum, the reason).</summary>
public sealed record LeaveRestrictionRefusal(string Key, string RestrictionCode, DateOnly Day, int? MaxPeople, string? Reason);

/// <summary>
/// The two leave restrictions of slice S1.73b (FR-HRM-LVE-09, R-1271 to R-1273), pure. A <b>blackout</b> refuses any taken day inside its dates. A <b>team maximum</b> refuses a day on which the
/// people of the requester's team already away, plus the requester, would be more than the maximum. Both dates and the maximum are the customer's entries (AS-4): nothing is built in.
/// </summary>
public static class LeaveRestrictionChecks
{
    public const string BlackoutKey = "errors.hrm.leave.request.blackout";
    public const string TeamFullKey = "errors.hrm.leave.request.team_full";
    public const string KindBlackout = "blackout";
    public const string KindMaxConcurrent = "max_concurrent";

    /// <summary>The first taken day (in date order) that falls inside a blackout; null when none does.</summary>
    public static LeaveRestrictionRefusal? Blackout(IEnumerable<LeaveRestrictionView> restrictions, IEnumerable<DateOnly> takenDays)
    {
        ArgumentNullException.ThrowIfNull(restrictions);
        ArgumentNullException.ThrowIfNull(takenDays);
        var blackouts = restrictions.Where(r => r.Kind == KindBlackout).OrderBy(r => r.From).ThenBy(r => r.Code, StringComparer.Ordinal).ToList();
        foreach (var day in takenDays.OrderBy(d => d))
        {
            if (blackouts.FirstOrDefault(r => r.From <= day && day <= r.To) is { } hit)
            {
                return new LeaveRestrictionRefusal(BlackoutKey, hit.Code, day, null, hit.Reason);
            }
        }

        return null;
    }

    /// <summary>
    /// The team maximum on one day: <paramref name="othersAway"/> people of the team are away already, so the request makes <c>othersAway + 1</c>; refused when that is more than the maximum.
    /// </summary>
    public static LeaveRestrictionRefusal? TeamFull(LeaveRestrictionView restriction, DateOnly day, int othersAway)
    {
        ArgumentNullException.ThrowIfNull(restriction);
        return restriction.Kind == KindMaxConcurrent && restriction.MaxPeople is { } most && restriction.From <= day && day <= restriction.To && othersAway + 1 > most
            ? new LeaveRestrictionRefusal(TeamFullKey, restriction.Code, day, most, restriction.Reason)
            : null;
    }
}
