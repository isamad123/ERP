using System.Globalization;
using Erp.Hrm.Contracts.Attendance;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Attendance;

/// <summary>The server's location verdicts of a phone punch (FR-HRM-ATT-49). <c>unverified_offline</c> is what a phone shows until the server answers; it is never stored (R-879).</summary>
public static class LocationResults
{
    public const string Inside = "inside";
    public const string Outside = "outside";
    public const string AccuracyInsufficient = "accuracy_insufficient";
    public const string LocationUnavailable = "location_unavailable";
    public const string ServicesDisabled = "services_disabled";
    public const string MockSuspected = "mock_suspected";
    public const string UnrecognizedLocation = "unrecognized_location";

    public static IReadOnlyList<string> All { get; } = [Inside, Outside, AccuracyInsufficient, LocationUnavailable, ServicesDisabled, MockSuspected, UnrecognizedLocation];
}

/// <summary>What the phone reported about its position: a position, none (no fix) or location switched off.</summary>
public static class LocationStatuses
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string ServicesDisabled = "services_disabled";

    public static IReadOnlyList<string> All { get; } = [Ok, Unavailable, ServicesDisabled];
}

/// <summary>The kinds of location exception a phone punch may raise (FR-HRM-ATT-55; slice S1.64b Build item 10).</summary>
public static class LocationExceptionKinds
{
    public const string OutsideFence = "outside_fence";
    public const string AccuracyInsufficient = "accuracy_insufficient";
    public const string LocationUnavailable = "location_unavailable";
    public const string ServicesDisabled = "services_disabled";
    public const string MockSuspected = "mock_suspected";
    public const string UnrecognizedLocation = "unrecognized_location";
    public const string FieldDutyOutside = "field_duty_outside";
    public const string ClockSkew = "clock_skew";
    public const string LateSync = "late_sync";

    public static IReadOnlyList<string> All { get; } =
        [OutsideFence, AccuracyInsufficient, LocationUnavailable, ServicesDisabled, MockSuspected, UnrecognizedLocation, FieldDutyOutside, ClockSkew, LateSync];

    /// <summary>Kinds about the place of the punch: the employee's reason is asked for them when the policy says so (ATT-37).</summary>
    public static IReadOnlyList<string> AboutPlace { get; } =
        [OutsideFence, AccuracyInsufficient, LocationUnavailable, ServicesDisabled, MockSuspected, UnrecognizedLocation, FieldDutyOutside];

    /// <summary>Kinds whose punch does not count until the review approves it (R-874, R-876): a punch sent after the backdating window and routed to review.</summary>
    public static IReadOnlyList<string> Holding { get; } = [LateSync];
}

/// <summary>The reviewers a location exception may go to (R-875): the line manager, the manager one level above, HR administrators.</summary>
public static class LocationRoutes
{
    public const string Supervisor = "supervisor";
    public const string Manager = "manager";
    public const string Hr = "hr";

    public static IReadOnlyList<string> All { get; } = [Supervisor, Manager, Hr];
}

/// <summary>How the server answers a phone punch (slice S1.64b Build item 7): accepted, accepted with a flag, kept for review, or refused with a reason.</summary>
public enum CaptureOutcome
{
    Accepted,
    Flagged,
    InReview,
    Rejected,
}

/// <summary>One boundary of the person's sites judged against the reported position (the caller asks <see cref="IGeoService.Judge"/>).</summary>
public sealed record FenceJudgement(Guid SiteId, Guid FenceId, GeoJudgement Judgement);

/// <summary>
/// What the server knows about one phone punch when it decides (all pure facts): the punch direction, what the phone reported about its position, the boundaries
/// judged (empty when no site applies or no position), whether any site applies at all, whether the position lies at the place of a field duty of the day, how exact the phone says
/// its position is, the faked-position signals, the kernel's clock and backdating flags, offline capture and the employee's reason.
/// </summary>
public sealed record CaptureFacts(
    string Direction,
    string LocationStatus,
    IReadOnlyList<FenceJudgement> Judgements,
    bool HasSites,
    bool InFieldAssignment,
    decimal? AccuracyM,
    bool MockReported,
    bool MockSeenOnDevice,
    bool ClockFlagged,
    bool LateForReview,
    bool Offline,
    string? Reason);

/// <summary>
/// The server's decision on a phone punch: the outcome, the stored verdict, the refusal key (rejected only), the exception it raises (kind, severity, reviewer;
/// a null reviewer means listed only), the site and boundary version judged, the distance outside (0 inside), the distance band stored on the event, and whether a punch that is not inside the person's own
/// sites was at the place of a field duty (G25, R-3787: said beside the verdict, which stays the fact about the sites).
/// </summary>
public sealed record CaptureDecision(
    CaptureOutcome Outcome,
    string Result,
    string? RefusalKey,
    string? ExceptionKind,
    string? Severity,
    string? Route,
    decimal? DistanceM,
    Guid? SiteId,
    Guid? FenceId,
    string? DistanceBand,
    bool AtFieldDuty = false);

/// <summary>
/// The rules of a phone punch under the <c>attendance_location</c> policy in force at capture (slice S1.64b Build items 7 to 10; FR-HRM-ATT-36 to -39, -47 to -49,
/// -51, -55, -57, -65, -66; BR-ATT-A, BR-ATT-B; rulings R-874 to R-879). Pure: the server decides every outcome from these facts, the phone only shows a preview.
/// <list type="bullet">
/// <item>Every mode refuses a punch type the policy does not allow, an offline punch the policy does not allow, and (mode A only, R-800) a suspected faked position the
/// policy blocks.</item>
/// <item><b>A</b> accepts only a position judged inside a boundary of the person's sites under the accuracy rule; anything else is refused with the verdict and the distance.</item>
/// <item><b>B</b> accepts every punch; anything but inside is flagged as an exception with the distance and the reason.</item>
/// <item><b>C</b> accepts every punch; the verdict is kept for information, only a missing position or a faked one is flagged.</item>
/// <item><b>D</b> accepts inside the person's sites or the field-duty assignment; elsewhere it is flagged as field duty outside the assignment. A position at the place of a
/// field duty that is less exact than the policy's threshold does not count as being there: it is flagged as not accurate enough, and whoever reviews field duty outside the assignment is asked when the
/// policy names nobody for accuracy (review point R-3810).</item>
/// </list>
/// A punch the kernel received after the backdating window with review asked for is kept for review (late synchronisation, it counts once approved); a clock far
/// from the server's is flagged when nothing else is. One exception per punch: the most telling kind.
/// </summary>
public static class LocationCaptureRules
{
    public const string EventTypeNotAllowed = "errors.hrm.location.event_type_not_allowed";
    public const string OfflineNotAllowed = "errors.hrm.location.offline_not_allowed";
    public const string MockBlocked = "errors.hrm.location.mock_blocked";
    public const string ReasonRequired = "errors.hrm.location.reason_required";
    public const string RefusedOutside = "errors.hrm.location.outside";
    public const string RefusedAccuracy = "errors.hrm.location.accuracy_insufficient";
    public const string RefusedUnavailable = "errors.hrm.location.location_unavailable";
    public const string RefusedServicesDisabled = "errors.hrm.location.services_disabled";
    public const string BrowserNotAllowed = "errors.hrm.location.browser_not_allowed";
    public const string RefusedUnrecognized = "errors.hrm.location.unrecognized_location";

    /// <summary>The band of a punch judged inside a boundary.</summary>
    public const string BandNone = "none";

    public static CaptureDecision Decide(AttendanceLocationPolicy policy, CaptureFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);
        var (geometry, chosen, distance) = Placement(facts);
        var mock = facts.MockReported || facts.MockSeenOnDevice;
        var exact = facts.AccuracyM is { } accuracy && accuracy <= policy.AccuracyThresholdM;
        var atDuty = facts.InFieldAssignment && exact;
        var dutyUnsure = policy.Mode == AttendanceLocationPolicy.ModeFieldDuty && facts.LocationStatus == LocationStatuses.Ok && facts.InFieldAssignment && !exact;
        if (dutyUnsure && geometry == LocationResults.UnrecognizedLocation)
        {
            geometry = LocationResults.AccuracyInsufficient; // the place of the duty is the one there is to judge
        }

        var result = facts.LocationStatus switch
        {
            LocationStatuses.Unavailable => LocationResults.LocationUnavailable,
            LocationStatuses.ServicesDisabled => LocationResults.ServicesDisabled,
            _ => mock ? LocationResults.MockSuspected : geometry,
        };
        var band = geometry == LocationResults.Inside ? BandNone : distance is { } d && geometry == LocationResults.Outside ? policy.RouteFor(d)?.Severity : null;
        CaptureDecision Make(CaptureOutcome outcome, string? refusal = null, string? kind = null)
        {
            var (severity, route) = kind is null ? (null, null) : Review(policy, kind, distance);
            if (dutyUnsure && kind == LocationExceptionKinds.AccuracyInsufficient && route is null)
            {
                var (dutySeverity, dutyRoute) = Review(policy, LocationExceptionKinds.FieldDutyOutside, distance);
                (severity, route) = (severity ?? dutySeverity, dutyRoute);
            }

            return new CaptureDecision(outcome, result, refusal, kind, severity, route, distance, chosen?.SiteId, chosen?.FenceId, band, AtFieldDuty(atDuty, result));
        }

        if (!policy.AllowedEventTypes.Contains(facts.Direction, StringComparer.Ordinal))
        {
            return Make(CaptureOutcome.Rejected, EventTypeNotAllowed);
        }

        if (facts.Offline && !policy.OfflineAllowed)
        {
            return Make(CaptureOutcome.Rejected, OfflineNotAllowed);
        }

        if (mock && policy.MockLocation == AttendanceLocationPolicy.MockBlock)
        {
            return Make(CaptureOutcome.Rejected, MockBlocked);
        }

        // The place: what the phone could not give first, then a faked position, then where the position lies.
        var statusKind = facts.LocationStatus switch
        {
            LocationStatuses.Unavailable => LocationExceptionKinds.LocationUnavailable,
            LocationStatuses.ServicesDisabled => LocationExceptionKinds.ServicesDisabled,
            _ => null,
        };
        var geometryKind = geometry switch
        {
            LocationResults.Inside => null,
            LocationResults.AccuracyInsufficient => LocationExceptionKinds.AccuracyInsufficient,
            LocationResults.Outside => LocationExceptionKinds.OutsideFence,
            _ => LocationExceptionKinds.UnrecognizedLocation,
        };

        string? placeKind;
        switch (policy.Mode)
        {
            case AttendanceLocationPolicy.ModeStrict:
                if (statusKind is not null || geometryKind is not null)
                {
                    return Make(CaptureOutcome.Rejected, (statusKind ?? geometryKind) switch
                    {
                        LocationExceptionKinds.LocationUnavailable => RefusedUnavailable,
                        LocationExceptionKinds.ServicesDisabled => RefusedServicesDisabled,
                        LocationExceptionKinds.AccuracyInsufficient => RefusedAccuracy,
                        LocationExceptionKinds.OutsideFence => RefusedOutside,
                        _ => RefusedUnrecognized,
                    });
                }

                placeKind = mock ? LocationExceptionKinds.MockSuspected : null;
                break;
            case AttendanceLocationPolicy.ModeException:
                placeKind = statusKind ?? (mock ? LocationExceptionKinds.MockSuspected : geometryKind);
                break;
            case AttendanceLocationPolicy.ModeUnrestricted:
                placeKind = statusKind ?? (mock ? LocationExceptionKinds.MockSuspected : null);
                break;
            default: // D: field duty
                var permitted = atDuty || geometry == LocationResults.Inside;
                placeKind = statusKind ?? (mock ? LocationExceptionKinds.MockSuspected : permitted ? null : dutyUnsure ? LocationExceptionKinds.AccuracyInsufficient : LocationExceptionKinds.FieldDutyOutside);
                break;
        }

        if (placeKind is not null && policy.ReasonMandatory && string.IsNullOrWhiteSpace(facts.Reason))
        {
            return Make(CaptureOutcome.Rejected, ReasonRequired);
        }

        if (facts.LateForReview)
        {
            return Make(CaptureOutcome.InReview, kind: LocationExceptionKinds.LateSync);
        }

        var kind = placeKind ?? (facts.ClockFlagged ? LocationExceptionKinds.ClockSkew : null);
        return kind is null ? Make(CaptureOutcome.Accepted) : Make(CaptureOutcome.Flagged, kind: kind);
    }

    /// <summary>
    /// The punch lies at the place of a field duty of the day and not inside one of the person's own sites (G25, R-3787; FR-HRM-ATT-39, -70). Never said of a position that was not given, is not exact enough or is suspected to be faked.
    /// </summary>
    private static bool AtFieldDuty(bool atDuty, string result) =>
        atDuty && (result is LocationResults.Outside or LocationResults.AccuracyInsufficient or LocationResults.UnrecognizedLocation);

    /// <summary>
    /// The decision on a check-in in the browser of somebody the policy covers (X1, R-3330; FR-HRM-ATT-35 to -39): a browser gives no position, so it is judged as a punch without one. Mode A refuses it
    /// and names the phone app; B and D keep it as an exception; C, which takes a punch from any place, does not flag it. An event type the policy does not allow is refused in every mode.
    /// </summary>
    public static CaptureDecision DecideBrowser(AttendanceLocationPolicy policy, string direction, string? reason)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var decision = Decide(policy, new CaptureFacts(direction, LocationStatuses.Unavailable, [], false, false, null, false, false, false, false, false, reason));
        return decision.RefusalKey switch
        {
            EventTypeNotAllowed => decision,
            RefusedUnavailable => decision with { RefusalKey = BrowserNotAllowed },
            _ when policy.Mode == AttendanceLocationPolicy.ModeUnrestricted => new CaptureDecision(CaptureOutcome.Accepted, decision.Result, null, null, null, null, null, null, null, null),
            _ => decision,
        };
    }

    /// <summary>
    /// The severity and reviewer of an exception (ATT-57, -66): for a distance kind a matching step of the distance routes wins; else the policy's entry for the kind
    /// (reviewer <c>none</c> = listed only); a late punch held for review always has a reviewer, HR when the policy names none (R-878).
    /// </summary>
    public static (string? Severity, string? Route) Review(AttendanceLocationPolicy policy, string kind, decimal? distanceM)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (kind is LocationExceptionKinds.OutsideFence or LocationExceptionKinds.FieldDutyOutside && distanceM is { } d && policy.RouteFor(d) is { } step)
        {
            return (step.Severity, step.Route);
        }

        var entry = policy.TypeFor(kind);
        var route = entry is null || entry.Route == AttendanceLocationPolicy.RouteNone ? null : entry.Route;
        if (route is null && LocationExceptionKinds.Holding.Contains(kind))
        {
            route = LocationRoutes.Hr;
        }

        return (entry?.Severity, route);
    }

    /// <summary>
    /// The verdict of the position against the person's boundaries (BR-ATT-A): inside when any boundary holds it (the nearest one named), else accuracy insufficient
    /// when any boundary cannot tell, else outside the nearest boundary with that distance; unrecognized when no boundary applies or no position was given.
    /// </summary>
    public static (string Result, FenceJudgement? Chosen, decimal? DistanceM) Placement(CaptureFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.LocationStatus != LocationStatuses.Ok || facts.Judgements.Count == 0)
        {
            return (LocationResults.UnrecognizedLocation, null, null);
        }

        static FenceJudgement Nearest(IEnumerable<FenceJudgement> js) =>
            js.OrderBy(j => j.Judgement.BoundaryDistanceM).ThenBy(j => j.SiteId).ThenBy(j => j.FenceId).First();
        var inside = facts.Judgements.Where(j => j.Judgement.Result == GeoResults.Inside).ToList();
        if (inside.Count > 0)
        {
            return (LocationResults.Inside, Nearest(inside), 0m);
        }

        var unsure = facts.Judgements.Where(j => j.Judgement.Result == GeoResults.AccuracyInsufficient).ToList();
        var chosen = Nearest(unsure.Count > 0 ? unsure : facts.Judgements);
        return (unsure.Count > 0 ? LocationResults.AccuracyInsufficient : LocationResults.Outside, chosen, Math.Max(0m, chosen.Judgement.BoundaryDistanceM));
    }

    /// <summary>The rounded cell of a position for aggregate reports (DAT-06, ATT-81): latitude and longitude rounded half away from zero to the given decimals.</summary>
    public static string GridCell(GeoPoint point, int decimals)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        var format = "F" + decimals.ToString(CultureInfo.InvariantCulture);
        return Math.Round(point.Latitude, decimals, MidpointRounding.AwayFromZero).ToString(format, CultureInfo.InvariantCulture) + ","
            + Math.Round(point.Longitude, decimals, MidpointRounding.AwayFromZero).ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>The last day a position is kept: the punch's day plus the retention months (slice item 15, R-871).</summary>
    public static DateOnly RetentionUntil(DateOnly eventDate, int months) => eventDate.AddMonths(months);

    /// <summary>
    /// The order rule of phone punches when the customer switches it on (ATT-51, setting <c>hrm.att.mobile_sequence_rule</c>): an out needs an in before it on the
    /// day, and an in needs the day's last in-or-out to be an out (or none). Breaks are not checked.
    /// </summary>
    public static bool SequenceAllowed(string direction, string? lastInOrOut) => direction switch
    {
        AttendanceDirections.Out => lastInOrOut == AttendanceDirections.In,
        AttendanceDirections.In => lastInOrOut != AttendanceDirections.In,
        _ => true,
    };
}
