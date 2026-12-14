namespace Erp.Hrm.Application.Attendance;

/// <summary>The lifecycle of an attendance site (FR-HRM-ATT-30): draft, pending (a temporary site waiting for approval), active, inactive, archived.</summary>
public static class SiteStatuses
{
    public const string Draft = "draft";
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Inactive = "inactive";
    public const string Archived = "archived";
}

/// <summary>The kinds of attendance location of FR-HRM-ATT-23.</summary>
public static class SiteKinds
{
    public static IReadOnlyList<string> All { get; } =
        ["office", "branch", "factory", "warehouse", "project_site", "customer_premises", "construction_site", "temporary_field", "other"];
}

/// <summary>How a site reaches a person on a day (FR-HRM-ATT-27, -28).</summary>
public static class SiteRoles
{
    public const string Primary = "primary";
    public const string Secondary = "secondary";

    /// <summary>The site a published roster line names for that day.</summary>
    public const string Roster = "roster";
}

/// <summary>One version of one boundary of a site, as the rules read it.</summary>
public sealed record FenceVersionRow(Guid Id, int FenceNo, int VersionNo, DateOnly ValidFrom, DateOnly? ValidTo, bool Withdrawn);

/// <summary>A site's dates and state, as the rules read them.</summary>
public sealed record SiteState(string Status, DateOnly? EffectiveFrom, DateOnly? EffectiveTo, bool Temporary, DateTimeOffset? ExpiresAt);

/// <summary>An applicability row that matched a person on a day.</summary>
public sealed record ApplicabilityMatch(Guid RowId, Guid SiteId, string Kind, int Precedence, bool Named, DateOnly ValidFrom);

/// <summary>The sites of one person on one day: the primary site (the roster's site of the day replaces it), the secondary sites, and the rows that decided.</summary>
public sealed record SiteResolution(Guid? PrimarySiteId, Guid? PrimaryRowId, IReadOnlyList<Guid> SecondarySiteIds, Guid? RosterSiteId);

/// <summary>
/// Pure rules of attendance sites, fences and applicability (slice S1.64a Build items 2 and 3; FR-HRM-ATT-27 to -30). Nothing here reads the clock or the database:
/// every day and instant is given.
/// </summary>
public static class SiteRules
{
    public const string BadStatus = "errors.hrm.site.bad_status";
    public const string NotDraft = "errors.hrm.site.not_draft";
    public const string LocationTaken = "errors.hrm.site.location_taken";
    public const string LocationUnknown = "errors.hrm.site.location_unknown";
    public const string KindUnknown = "errors.hrm.site.kind_unknown";
    public const string ExpiryRequired = "errors.hrm.site.expiry_required";
    public const string ExpiryPassed = "errors.hrm.site.expiry_passed";
    public const string ExpiryNotTemporary = "errors.hrm.site.expiry_not_temporary";
    public const string FromInPast = "errors.hrm.site.from_in_past";
    public const string ToBeforeFrom = "errors.hrm.site.to_before_from";
    public const string NoFence = "errors.hrm.site.no_fence";
    public const string EndFromTomorrow = "errors.hrm.site.end_from_tomorrow";
    public const string FenceNotYours = "errors.hrm.fence.not_yours";
    public const string OwnerUnknown = "errors.hrm.site.owner_unknown";
    public const string TooManyOwners = "errors.hrm.site.too_many_owners";
    public const string FenceFromInPast = "errors.hrm.fence.from_in_past";
    public const string FenceChangeFromTomorrow = "errors.hrm.fence.change_from_tomorrow";
    public const string FenceNumber = "errors.hrm.fence.number";
    public const string FenceStarted = "errors.hrm.fence.started";
    public const string FenceWithdrawn = "errors.hrm.fence.withdrawn";
    public const string SiteClosed = "errors.hrm.fence.site_closed";
    public const string FenceOutsideSite = "errors.hrm.fence.outside_site";
    public const string ApplicabilityTarget = "errors.hrm.site_applicability.target";
    public const string ApplicabilityStarted = "errors.hrm.site_applicability.started";
    public const string ApplicabilityEnded = "errors.hrm.site_applicability.ended";
    public const string EmployeeUnknown = "errors.hrm.site_applicability.employee_unknown";

    public const int MaxFences = 20;
    public const int MaxOwners = 20;

    /// <summary>True when the status may move from <paramref name="from"/> to <paramref name="to"/> (the database rule <c>hrm.tg_attendance_sites_rules</c> says the same).</summary>
    public static bool CanMove(string from, string to) => (from, to) switch
    {
        (SiteStatuses.Draft, SiteStatuses.Pending or SiteStatuses.Active or SiteStatuses.Archived) => true,
        (SiteStatuses.Pending, SiteStatuses.Active or SiteStatuses.Draft or SiteStatuses.Archived) => true,
        (SiteStatuses.Active, SiteStatuses.Inactive) => true,
        (SiteStatuses.Inactive, SiteStatuses.Active or SiteStatuses.Archived) => true,
        _ => false,
    };

    /// <summary>
    /// True when the site may validate events on the day (FR-HRM-ATT-29, -30): it was activated (an archived site keeps the days it was in force), the day is within its effective dates, and a temporary site has not
    /// expired by the end of that day's instant (<paramref name="at"/>; the capture of part b passes the event's instant, a day view the day's end).
    /// </summary>
    public static bool InForce(SiteState site, DateOnly day, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(site);
        // An archived site that was once in force keeps its past days (review S1.64 M3): only a site that was active has a first day (a refused or returned request clears it).
        if (site.Status is not (SiteStatuses.Active or SiteStatuses.Inactive or SiteStatuses.Archived) || site.EffectiveFrom is not { } from || day < from
            || (site.EffectiveTo is { } to && day >= to) || (site.Status == SiteStatuses.Archived && site.EffectiveTo is null))
        {
            return false;
        }

        return !site.Temporary || site.ExpiresAt is not { } expires || at < expires;
    }

    /// <summary>The version of each boundary in force on the day (withdrawn versions never are), by boundary number.</summary>
    public static IReadOnlyList<FenceVersionRow> InForce(IEnumerable<FenceVersionRow> versions, DateOnly day) =>
        [.. (versions ?? throw new ArgumentNullException(nameof(versions)))
            .Where(v => !v.Withdrawn && v.ValidFrom <= day && (v.ValidTo is null || day < v.ValidTo))
            .GroupBy(v => v.FenceNo)
            .Select(g => g.OrderByDescending(v => v.ValidFrom).ThenByDescending(v => v.VersionNo).First())
            .OrderBy(v => v.FenceNo)];

    /// <summary>
    /// When a new version of a boundary may start (FR-HRM-ATT-30): never before the company's today; a boundary's first version may start today, a change only from
    /// tomorrow, so no day that may already have events is judged by two boundaries. Null when the date is fine.
    /// </summary>
    public static string? NewVersionProblem(DateOnly validFrom, DateOnly today, bool firstVersion) =>
        validFrom < today ? FenceFromInPast : !firstVersion && validFrom <= today ? FenceChangeFromTomorrow : null;

    /// <summary>
    /// What a new version from <paramref name="validFrom"/> does to the earlier versions of the same boundary: the one running on that day ends there; versions starting
    /// on or after it (not yet started, since <see cref="NewVersionProblem"/> keeps them in the future) are withdrawn. Ids of the rows to end and to withdraw.
    /// </summary>
    public static (IReadOnlyList<Guid> End, IReadOnlyList<Guid> Withdraw) Supersede(IEnumerable<FenceVersionRow> versions, DateOnly validFrom)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var live = versions.Where(v => !v.Withdrawn).ToList();
        return ([.. live.Where(v => v.ValidFrom < validFrom && (v.ValidTo is null || v.ValidTo > validFrom)).Select(v => v.Id)],
                [.. live.Where(v => v.ValidFrom >= validFrom).Select(v => v.Id)]);
    }

    /// <summary>The next version number of a boundary (one more than the highest, withdrawn ones counted: a number is never reused).</summary>
    public static int NextVersion(IEnumerable<FenceVersionRow> versions, int fenceNo) =>
        (versions ?? throw new ArgumentNullException(nameof(versions))).Where(v => v.FenceNo == fenceNo).Select(v => v.VersionNo).DefaultIfEmpty(0).Max() + 1;

    /// <summary>
    /// The sites of a person on a day from the rows that matched them (FR-HRM-ATT-27, -28). The primary site is the matching primary row with the lowest precedence; on
    /// a tie a row naming the person beats a rule, then the later first day, then the row id (so the answer is always the same). Every other site of a matching row is
    /// secondary. A published roster line's site for the day replaces the primary site (the usual primary becomes secondary that day). Only sites in force on the day
    /// are given (<paramref name="inForce"/>).
    /// </summary>
    public static SiteResolution Resolve(IEnumerable<ApplicabilityMatch> matches, Guid? rosterSiteId, IReadOnlySet<Guid> inForce)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(inForce);
        var live = matches.Where(m => inForce.Contains(m.SiteId)).ToList();
        var primary = live.Where(m => m.Kind == SiteRoles.Primary)
            .OrderBy(m => m.Precedence).ThenByDescending(m => m.Named).ThenByDescending(m => m.ValidFrom).ThenBy(m => m.RowId).FirstOrDefault();
        var roster = rosterSiteId is { } r && inForce.Contains(r) ? r : (Guid?)null;
        var chosen = roster ?? primary?.SiteId;
        var secondary = live.Select(m => m.SiteId).Where(s => s != chosen).Distinct().OrderBy(s => s).ToList();
        return new SiteResolution(chosen, roster is null ? primary?.RowId : null, secondary, roster);
    }

    /// <summary>True when an applicability row is in force on the day.</summary>
    public static bool RowInForce(DateOnly validFrom, DateOnly? validTo, DateOnly day) => validFrom <= day && (validTo is null || day < validTo);
}
