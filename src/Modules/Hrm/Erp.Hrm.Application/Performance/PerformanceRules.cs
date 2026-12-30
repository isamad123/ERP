using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Performance;

/// <summary>
/// Pure rules of performance (slice S1.49a; FR-HRM-PRF-01, PRF-02): the phases of a cycle and their deadlines, the order a cycle moves through, the checks of a goal,
/// the weights of a cascade and the progress percentage computed in decimal. No number is built in: periods, deadlines and weights are the customer's data. Percentages
/// and weights are fractions (0.25 means 25 percent), as the data standard stores them.
/// </summary>
public static class PerformanceRules
{
    public const string Required = "errors.hrm.performance.required";
    public const string TextTooLong = "errors.hrm.performance.text_too_long";
    public const string CycleTypeInvalid = "errors.hrm.performance.cycle_type_invalid";
    public const string PeriodInvalid = "errors.hrm.performance.period_invalid";
    public const string PhasesInvalid = "errors.hrm.performance.phases_invalid";
    public const string PhasesOutOfOrder = "errors.hrm.performance.phases_out_of_order";
    public const string ReviewTypesInvalid = "errors.hrm.performance.review_types_invalid";
    public const string RuleInvalid = "errors.hrm.performance.eligibility_rule_invalid";
    public const string FormUnknown = "errors.hrm.performance.form_unknown";
    public const string FormNotPublished = "errors.hrm.performance.form_not_published";
    public const string CycleUnknown = "errors.hrm.performance.cycle_unknown";
    public const string CycleNotDraft = "errors.hrm.performance.cycle_not_draft";
    public const string CycleClosed = "errors.hrm.performance.cycle_closed";
    public const string CycleNotOpen = "errors.hrm.performance.cycle_not_open";
    public const string CycleNoParticipants = "errors.hrm.performance.cycle_no_participants";
    public const string CannotAdvance = "errors.hrm.performance.cannot_advance";
    public const string ParticipantUnknown = "errors.hrm.performance.participant_unknown";
    public const string ParticipantExists = "errors.hrm.performance.participant_exists";
    public const string ReasonRequired = "errors.hrm.performance.reason_required";
    public const string EmploymentUnknown = "errors.hrm.performance.employment_unknown";
    public const string EmploymentClosed = "errors.hrm.performance.employment_closed";
    public const string NotExcluded = "errors.hrm.performance.not_excluded";
    public const string AlreadyExcluded = "errors.hrm.performance.already_excluded";

    public const string GoalUnknown = "errors.hrm.performance.goal_unknown";
    public const string FrameworkInvalid = "errors.hrm.performance.framework_invalid";
    public const string WeightInvalid = "errors.hrm.performance.weight_invalid";
    public const string WeightsMismatch = "errors.hrm.performance.weights_mismatch";
    public const string TargetInvalid = "errors.hrm.performance.target_invalid";
    public const string OwnerInvalid = "errors.hrm.performance.owner_invalid";
    public const string GoalNotEditable = "errors.hrm.performance.goal_not_editable";
    public const string GoalWaiting = "errors.hrm.performance.goal_waiting";
    public const string GoalNotApproved = "errors.hrm.performance.goal_not_approved";
    public const string GoalNotWaiting = "errors.hrm.performance.goal_not_waiting";
    public const string VersionPending = "errors.hrm.performance.version_pending";
    public const string WeightLocked = "errors.hrm.performance.weight_locked";
    public const string ParentHasChildren = "errors.hrm.performance.parent_has_children";
    public const string ParentNotUsable = "errors.hrm.performance.parent_not_usable";
    public const string ChildrenRequired = "errors.hrm.performance.children_required";
    public const string TooMany = "errors.hrm.performance.too_many";
    public const string ProgressInvalid = "errors.hrm.performance.progress_invalid";
    public const string ActualInvalid = "errors.hrm.performance.actual_invalid";
    public const string BaselineRequired = "errors.hrm.performance.baseline_required";
    public const string ProgressNeeded = "errors.hrm.performance.progress_needed";

    /// <summary>A bare percentage for a goal with a target figure (G34, B161). The key ends in <c>required</c> because the phones in use read only the last word of a key and have a text for that one.</summary>
    public const string FigureRequired = "errors.hrm.performance.figure.required";
    public const string FileUnknown = "errors.hrm.performance.file_unknown";
    public const string GoalClosedCycle = "errors.hrm.performance.goal_closed_cycle";
    public const string CompanyNeedsHr = "errors.hrm.performance.company_goal_needs_hr";

    public const int MaxChildren = 100;
    public const int MaxFiles = 10;

    public static IReadOnlyList<string> CycleTypes { get; } = ["annual", "half_yearly", "quarterly", "continuous"];

    public static IReadOnlyList<string> ReviewTypes { get; } = ["self", "manager", "skip_level", "peer", "360"];

    public static IReadOnlyList<string> Frameworks { get; } = ["kpi", "okr", "scorecard"];

    /// <summary>The phases of a cycle in order (FR-HRM-PRF-01); each has a deadline.</summary>
    public static IReadOnlyList<string> Phases { get; } = ["goal_setting", "self_review", "manager_review", "calibration_input", "sign_off"];

    /// <summary>The order a cycle moves through; closing is allowed from any open state.</summary>
    public static IReadOnlyList<string> StatusOrder { get; } = ["draft", "goal_setting", "in_progress", "reviewing", "closed"];

    public static bool IsOpen(string status) => status is "goal_setting" or "in_progress" or "reviewing";

    /// <summary>The next status when a cycle is advanced (open states only: goal setting, then in progress, then reviewing), or null.</summary>
    public static string? NextStatus(string status) => status switch
    {
        "goal_setting" => "in_progress",
        "in_progress" => "reviewing",
        _ => null,
    };

    /// <summary>Whether goals may be made, changed and given progress in a cycle in this status (goal setting and while the year runs; not once it is in review).</summary>
    public static bool GoalsOpen(string status) => status is "draft" or "goal_setting" or "in_progress" or "reviewing";

    /// <summary>The phases of a cycle as stored or sent: an object with the five phase codes and an ISO date each, none before the period starts and none before the one ahead of it.</summary>
    public static (IReadOnlyDictionary<string, DateOnly>? Phases, string? Error) ParsePhases(JsonElement? json, DateOnly periodStart)
    {
        if (json is not { ValueKind: JsonValueKind.Object } obj || obj.EnumerateObject().Count() != Phases.Count)
        {
            return (null, PhasesInvalid);
        }

        var map = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var phase in Phases)
        {
            if (!obj.TryGetProperty(phase, out var value) || value.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return (null, PhasesInvalid);
            }

            map[phase] = date;
        }

        DateOnly previous = periodStart;
        foreach (var phase in Phases)
        {
            if (map[phase] < previous)
            {
                return (null, PhasesOutOfOrder);
            }

            previous = map[phase];
        }

        return (map, null);
    }

    public static string PhasesJson(IReadOnlyDictionary<string, DateOnly> phases) =>
        JsonSerializer.Serialize(Phases.ToDictionary(p => p, p => phases[p].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    /// <summary>The review types of a cycle: at least one, each a known type, no repeats.</summary>
    public static string? CheckReviewTypes(IReadOnlyList<string>? types) =>
        types is null || types.Count == 0 || types.Any(t => !ReviewTypes.Contains(t, StringComparer.Ordinal)) || types.Distinct(StringComparer.Ordinal).Count() != types.Count ? ReviewTypesInvalid : null;

    /// <summary>The phases whose deadline has come and that were not reminded yet, in order; nothing for a cycle that is not open.</summary>
    public static IReadOnlyList<string> PhasesDue(string status, IReadOnlyDictionary<string, DateOnly> phases, DateOnly today, IReadOnlySet<string> reminded) =>
        !IsOpen(status) ? [] : [.. Phases.Where(p => phases.TryGetValue(p, out var d) && d <= today && !reminded.Contains(p))];

    /// <summary>Who has something to do in a phase: the employee sets goals and reviews themself; the manager reviews and signs off (the manager's view of calibration input).</summary>
    public static bool ForEmployee(string phase) => phase is "goal_setting" or "self_review";

    public static string? CheckGoalText(string? title, string? description, string? perspective)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Required;
        }

        return title.Trim().Length > 300 || (description?.Length ?? 0) > 4000 || (perspective?.Length ?? 0) > 200 ? TextTooLong : null;
    }

    /// <summary>A weight is a fraction above zero and not above one (0.4 is 40 percent).</summary>
    public static string? CheckWeight(decimal? weight) => weight is { } w && w > 0m && w <= 1m ? null : WeightInvalid;

    /// <summary>The children's weights add up exactly to the parent's weight (decimal, no rounding).</summary>
    public static bool WeightsAddUp(decimal parentWeight, IEnumerable<decimal> childWeights) => childWeights.Sum() == parentWeight;

    /// <summary>
    /// A target is <c>{value, unit, direction, start?}</c>: <c>direction</c> is <c>higher</c> or <c>lower</c> (the better way) with a numeric <c>value</c>, or <c>none</c> (a goal without a
    /// number: progress is entered as a percentage). A lower-is-better goal needs a <c>start</c> (the baseline) above the value, a higher-is-better goal's start is zero unless given.
    /// </summary>
    public static (GoalTarget? Target, string? Error) ParseTarget(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } t)
        {
            return (null, TargetInvalid);
        }

        var known = new[] { "value", "unit", "direction", "start" };
        if (t.EnumerateObject().Any(p => !known.Contains(p.Name)))
        {
            return (null, TargetInvalid);
        }

        var direction = t.TryGetProperty("direction", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (direction is not ("higher" or "lower" or "none"))
        {
            return (null, TargetInvalid);
        }

        var unit = t.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if ((unit?.Length ?? 0) > 50)
        {
            return (null, TargetInvalid);
        }

        decimal? value = null;
        decimal? start = null;
        if (direction != "none")
        {
            if (!t.TryGetProperty("value", out var v) || !TryNumber(v, out var num))
            {
                return (null, TargetInvalid);
            }

            value = num;
            if (t.TryGetProperty("start", out var s) && s.ValueKind != JsonValueKind.Null)
            {
                if (!TryNumber(s, out var st))
                {
                    return (null, TargetInvalid);
                }

                start = st;
            }

            if (direction == "lower")
            {
                if (start is null)
                {
                    return (null, BaselineRequired);
                }

                if (start <= value)
                {
                    return (null, TargetInvalid);
                }
            }
            else if (start is { } sh && sh >= value)
            {
                return (null, TargetInvalid);
            }
            else if (value <= (start ?? 0m))
            {
                return (null, TargetInvalid);
            }
        }

        return (new GoalTarget(direction, value, start, unit), null);
    }

    /// <summary>A JSON number, or a string holding one (the way a form or a spreadsheet sends it); decimal, never floating point for money-like figures.</summary>
    public static bool TryNumber(JsonElement e, out decimal value)
    {
        value = 0m;
        return e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(e.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    /// <summary>
    /// The progress of a goal as a fraction from its target and the actual figure (decimal): higher is better is (actual - start) / (value - start), lower is better is
    /// (start - actual) / (start - value); kept between 0 and 1 and rounded to six decimals. A goal without a number returns null (progress is entered).
    /// </summary>
    public static decimal? Compute(GoalTarget target, decimal actual)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Direction == "none" || target.Value is not { } value)
        {
            return null;
        }

        var start = target.Start ?? 0m;
        var raw = target.Direction == "lower" ? (start - actual) / (start - value) : (actual - start) / (value - start);
        return Math.Round(Math.Clamp(raw, 0m, 1m), 6, MidpointRounding.AwayFromZero);
    }

    /// <summary>A manually entered progress is a fraction from 0 to 1.</summary>
    public static string? CheckManualProgress(decimal? progress) => progress is { } p && p >= 0m && p <= 1m ? null : ProgressInvalid;
}

/// <summary>A parsed goal target: the direction (higher, lower or none), the value to reach, the baseline and the unit label.</summary>
public sealed record GoalTarget(string Direction, decimal? Value, decimal? Start, string? Unit);
