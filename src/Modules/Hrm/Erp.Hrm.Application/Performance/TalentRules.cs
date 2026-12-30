using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Performance;

/// <summary>The customer's distribution guideline of a cycle: the most people (percent of the cycle's signed-off participants) who may hold each rating. None built in (AS-4).</summary>
public sealed record CalibrationGuideline(bool Enforce, IReadOnlyList<GuidelineRating> Ratings);

/// <summary>One rating's limit, in percent with at most two places.</summary>
public sealed record GuidelineRating(string Rating, decimal MaxPercent);

/// <summary>The customer's 9-box rules of a cycle: performance bands (a band is reached from its minimum final score upwards) and the potential band codes. None built in (AS-4).</summary>
public sealed record GridRules(IReadOnlyList<GridBand> PerformanceBands, IReadOnlyList<string> PotentialBands);

/// <summary>A performance band and the lowest final score that reaches it.</summary>
public sealed record GridBand(string Code, decimal MinScore);

/// <summary>A rating over its limit under the guideline.</summary>
public sealed record GuidelineBreach(string Rating, int Count, int Total, decimal Percent, decimal MaxPercent);

/// <summary>
/// Pure rules of calibration, the talent grid, feedback, improvement plans, headcount plans and succession (slices S1.73c, S1.73d; FR-HRM-PRF-05 to PRF-08, WFP-01, WFP-02). Everything numeric
/// is read from the customer's own entries; nothing is decided here by a built-in number.
/// </summary>
public static class TalentRules
{
    public const string TextTooLong = "errors.hrm.talent.text_too_long";
    public const string TextRequired = "errors.hrm.talent.text_required";
    public const string NotSignedOff = "errors.hrm.talent.not_signed_off";
    public const string NotInCycle = "errors.hrm.talent.not_in_cycle";
    public const string SameRating = "errors.hrm.talent.same_rating";
    public const string PendingExists = "errors.hrm.talent.adjustment_pending";
    public const string CycleClosed = "errors.hrm.talent.cycle_closed";
    public const string NoGuideline = "errors.hrm.talent.no_guideline";
    public const string GuidelineBroken = "errors.hrm.talent.guideline_broken";
    public const string BadGuideline = "errors.hrm.talent.guideline_invalid";
    public const string NoGridRules = "errors.hrm.talent.no_grid_rules";
    public const string BadGridRules = "errors.hrm.talent.grid_rules_invalid";
    public const string UnknownBand = "errors.hrm.talent.unknown_band";
    public const string ReasonRequired = "errors.hrm.talent.reason_required";
    public const string NotYourself = "errors.hrm.talent.not_yourself";
    public const string NotYourTeam = "errors.hrm.talent.not_your_team";
    public const string PlanWrongState = "errors.hrm.talent.plan_wrong_state";
    public const string PlanSelf = "errors.hrm.talent.plan_self";
    public const string BadDates = "errors.hrm.talent.bad_dates";
    public const string CheckInDone = "errors.hrm.talent.check_in_closed";
    public const string NoPeriodPlan = "errors.hrm.talent.plan_not_draft";
    public const string PlanApprovedOnce = "errors.hrm.talent.plan_approved_exists";
    public const string PlanSelfApproval = "errors.hrm.talent.plan_own_approval";
    public const string BudgetCurrency = "errors.hrm.talent.budget_currency";
    public const string PostTwice = "errors.hrm.talent.post_twice";
    public const string UnitUnknown = "errors.hrm.talent.unit_unknown";
    public const string RoleUnknown = "errors.hrm.talent.role_unknown";
    public const string ReadinessUnknown = "errors.hrm.talent.readiness_unknown";
    public const string AlreadyNamed = "errors.hrm.talent.already_named";

    public const int MaxText = 4000;

    /// <summary>Counts per rating over ratings (a missing rating is not counted).</summary>
    public static IReadOnlyDictionary<string, int> Counts(IEnumerable<string?> ratings)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var rating in ratings)
        {
            if (string.IsNullOrWhiteSpace(rating))
            {
                continue;
            }

            counts[rating] = counts.GetValueOrDefault(rating) + 1;
        }

        return counts;
    }

    /// <summary>Percent with two places, half up; zero when nobody counts.</summary>
    public static decimal Percent(int count, int total) =>
        total <= 0 ? 0m : Math.Round(count * 100m / total, 2, MidpointRounding.AwayFromZero);

    /// <summary>The ratings over their limit (a rating the guideline does not list has no limit).</summary>
    public static IReadOnlyList<GuidelineBreach> Breaches(CalibrationGuideline guideline, IReadOnlyDictionary<string, int> counts)
    {
        ArgumentNullException.ThrowIfNull(guideline);
        ArgumentNullException.ThrowIfNull(counts);
        var total = counts.Values.Sum();
        var result = new List<GuidelineBreach>();
        foreach (var limit in guideline.Ratings)
        {
            var count = counts.GetValueOrDefault(limit.Rating);
            var percent = Percent(count, total);
            if (percent > limit.MaxPercent)
            {
                result.Add(new GuidelineBreach(limit.Rating, count, total, percent, limit.MaxPercent));
            }
        }

        return result;
    }

    /// <summary>Reads a guideline entered on a cycle; null with a reason when it is not usable.</summary>
    public static CalibrationGuideline? ParseGuideline(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("ratings", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var enforce = root.TryGetProperty("enforce", out var e) && e.ValueKind == JsonValueKind.True;
        var ratings = new List<GuidelineRating>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("rating", out var r) || r.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.GetString())
                || !item.TryGetProperty("maxPercent", out var m) || !TryDecimal(m, out var max) || max < 0 || max > 100 || ratings.Any(x => x.Rating == r.GetString()))
            {
                return null;
            }

            ratings.Add(new GuidelineRating(r.GetString()!, max));
        }

        return ratings.Count == 0 ? null : new CalibrationGuideline(enforce, ratings);
    }

    /// <summary>Reads the 9-box rules entered on a cycle; null when they are not usable (no bands, a repeated code or minimum).</summary>
    public static GridRules? ParseGridRules(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("performanceBands", out var perf) || perf.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("potentialBands", out var pot) || pot.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var bands = new List<GridBand>();
        foreach (var item in perf.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("code", out var c) || c.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(c.GetString())
                || !item.TryGetProperty("minScore", out var m) || !TryDecimal(m, out var min) || bands.Any(b => b.Code == c.GetString() || b.MinScore == min))
            {
                return null;
            }

            bands.Add(new GridBand(c.GetString()!, min));
        }

        var potential = new List<string>();
        foreach (var item in pot.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()) || potential.Contains(item.GetString()!))
            {
                return null;
            }

            potential.Add(item.GetString()!);
        }

        return bands.Count == 0 || potential.Count == 0 ? null : new GridRules([.. bands.OrderByDescending(b => b.MinScore)], potential);
    }

    /// <summary>The performance band a final score reaches: the band with the highest minimum not above the score; none when the score is under every minimum.</summary>
    public static string? PerformanceBand(GridRules rules, decimal score)
    {
        ArgumentNullException.ThrowIfNull(rules);
        foreach (var band in rules.PerformanceBands)
        {
            if (score >= band.MinScore)
            {
                return band.Code;
            }
        }

        return null;
    }

    private static bool TryDecimal(JsonElement element, out decimal value)
    {
        value = 0m;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    /// <summary>Who may read one piece of feedback: the giver and the receiver always; the receiver's line manager from visibility manager; HR from shared and for recognition.</summary>
    public static bool MayRead(string visibility, string kind, bool isGiver, bool isReceiver, bool isReceiversManager, bool isHrReader) =>
        isGiver || isReceiver
        || (isReceiversManager && visibility is "manager" or "shared")
        || (isHrReader && (visibility == "shared" || kind == "recognition"));

    /// <summary>The status an improvement plan item takes at a review: open stays open until marked; a plan can be completed only when no objective or milestone is open.</summary>
    public static bool CanComplete(IEnumerable<(string Kind, string Status)> items) =>
        items.All(i => i.Kind == "review" || i.Status != "open");

    /// <summary>Succession vacancy risk: a critical role is at risk when no ready successor is named, or when its holder is on notice; the reasons are keys.</summary>
    public static IReadOnlyList<string> VacancyRisk(int readySuccessors, bool holderOnNotice, bool vacant)
    {
        var reasons = new List<string>();
        if (vacant)
        {
            reasons.Add("vacant");
        }

        if (holderOnNotice)
        {
            reasons.Add("holder_on_notice");
        }

        if (readySuccessors == 0)
        {
            reasons.Add("no_ready_successor");
        }

        return reasons;
    }
}
