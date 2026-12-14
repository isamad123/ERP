using System.Text.Json;
using Erp.Hrm.Application.Policies;

namespace Erp.Hrm.Application.Attendance;

/// <summary>One step of the exception routing of an <c>attendance_location</c> policy: from this distance outside the site on, the exception has this severity and goes to this reviewer.</summary>
public sealed record LocationExceptionRoute(int FromDistanceM, string Severity, string Route);

/// <summary>
/// The parameters of the policy type <c>attendance_location</c> (slice S1.64a Build item 4; FR-HRM-ATT-35 to -41, -44; slice findings 3, 4, 8 and 9; D-29: a mode is
/// data, never a code branch). Every parameter is required and none has a default (AS-4): until a policy applies, the capture of part b treats location as not
/// configured. The modes:
/// <list type="bullet">
/// <item><b>A</b> strict geo-fence: only an accepted position inside an authorised fence (ATT-36).</item>
/// <item><b>B</b> geo-fence with exception: outside is accepted as an exception with distance and reason and routed (ATT-37).</item>
/// <item><b>C</b> unrestricted: any place, the position is kept for authorised supervisors and HR (ATT-38).</item>
/// <item><b>D</b> field duty: inside the field-duty assignment, otherwise flagged for review (ATT-39).</item>
/// </list>
/// Pure.
/// </summary>
public sealed record AttendanceLocationPolicy(
    string Mode,
    int AccuracyThresholdM,
    int DefaultRadiusM,
    int ToleranceM,
    IReadOnlyList<string> AllowedEventTypes,
    bool OfflineAllowed,
    bool PhotoRequired,
    bool ReasonMandatory,
    string MockLocation,
    bool RemoteWork,
    IReadOnlyList<LocationExceptionRoute> ExceptionRoutes)
{
    public const string PolicyType = "attendance_location";

    public const string ModeStrict = "A";
    public const string ModeException = "B";
    public const string ModeUnrestricted = "C";
    public const string ModeFieldDuty = "D";

    public const string MockFlag = "flag";
    public const string MockBlock = "block";

    public const string BlockOnlyStrict = "errors.hrm.policy.attendance_location.block_only_strict";
    public const string RemoteMode = "errors.hrm.policy.attendance_location.remote_mode";
    public const string RoutesNeeded = "errors.hrm.policy.attendance_location.routes_needed";
    public const string RoutesOrder = "errors.hrm.policy.attendance_location.routes_order";
    public const string EventTypeRepeated = "errors.hrm.policy.attendance_location.event_type_repeated";
    public const string ToleranceAboveRadius = "errors.hrm.policy.attendance_location.tolerance_above_radius";

    public static IReadOnlyList<string> Modes { get; } = [ModeStrict, ModeException, ModeUnrestricted, ModeFieldDuty];

    /// <summary>True for the modes that compare the position with a fence (A and B; D compares with the field assignment and the sites it names).</summary>
    public bool ChecksFence => Mode is ModeStrict or ModeException;

    /// <summary>The route of an exception this far outside: the step with the largest <see cref="LocationExceptionRoute.FromDistanceM"/> not above the distance; null when none applies.</summary>
    public LocationExceptionRoute? RouteFor(decimal distanceM) =>
        ExceptionRoutes.Where(r => r.FromDistanceM <= distanceM).OrderByDescending(r => r.FromDistanceM).FirstOrDefault();

    /// <summary>Reads parameters the schema and <see cref="Check"/> accepted.</summary>
    public static AttendanceLocationPolicy Parse(JsonElement p) => new(
        p.GetProperty("mode").GetString()!,
        p.GetProperty("accuracyThresholdM").GetInt32(),
        p.GetProperty("defaultRadiusM").GetInt32(),
        p.GetProperty("toleranceM").GetInt32(),
        [.. p.GetProperty("allowedEventTypes").EnumerateArray().Select(e => e.GetString()!)],
        p.GetProperty("offlineAllowed").GetBoolean(),
        p.GetProperty("photoRequired").GetBoolean(),
        p.GetProperty("reasonMandatory").GetBoolean(),
        p.GetProperty("mockLocation").GetString()!,
        p.GetProperty("remoteWork").GetBoolean(),
        [.. p.GetProperty("exceptionRoutes").EnumerateArray().Select(r => new LocationExceptionRoute(r.GetProperty("fromDistanceM").GetInt32(), r.GetProperty("severity").GetString()!, r.GetProperty("route").GetString()!))]);

    /// <summary>
    /// What the schema cannot say (errors by path, empty when valid): a faked position may be blocked only in mode A (finding 9); a policy for remote workers is mode B
    /// or C (ATT-44); modes B and D route their exceptions, so they need at least one route; routes rise strictly by distance; an event type is listed once; the
    /// tolerance is not wider than the default radius.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        var mode = Text(p, "mode");
        if (Text(p, "mockLocation") == MockBlock && mode is not null && mode != ModeStrict)
        {
            errors["mockLocation"] = [BlockOnlyStrict];
        }

        if (p.TryGetProperty("remoteWork", out var remote) && remote.ValueKind == JsonValueKind.True && mode is not null && mode is not (ModeException or ModeUnrestricted))
        {
            errors["mode"] = [RemoteMode];
        }

        if (p.TryGetProperty("exceptionRoutes", out var routes) && routes.ValueKind == JsonValueKind.Array)
        {
            if (routes.GetArrayLength() == 0 && mode is ModeException or ModeFieldDuty)
            {
                errors["exceptionRoutes"] = [RoutesNeeded];
            }

            int? last = null;
            var i = 0;
            foreach (var r in routes.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("fromDistanceM", out var from) && from.TryGetInt32(out var distance))
                {
                    if (last is { } before && distance <= before)
                    {
                        errors[$"exceptionRoutes[{i}].fromDistanceM"] = [RoutesOrder];
                    }

                    last = distance;
                }

                i++;
            }
        }

        if (p.TryGetProperty("allowedEventTypes", out var types) && types.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (types.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && !seen.Add(t.GetString()!)))
            {
                errors["allowedEventTypes"] = [EventTypeRepeated];
            }
        }

        if (Int(p, "toleranceM") is { } tolerance && Int(p, "defaultRadiusM") is { } radius && tolerance > radius)
        {
            errors["toleranceM"] = [ToleranceAboveRadius];
        }

        return errors;
    }

    private static string? Text(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}

/// <summary>The <c>attendance_location</c> type's check beyond its schema, registered beside the manifest (S1.32a pattern).</summary>
public sealed class AttendanceLocationCheck : IPolicyParameterCheck
{
    public string PolicyType => AttendanceLocationPolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => AttendanceLocationPolicy.Check(parameters);
}
