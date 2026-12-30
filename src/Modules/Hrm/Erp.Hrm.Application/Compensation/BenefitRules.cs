using System.Text.Json;

namespace Erp.Hrm.Application.Compensation;

/// <summary>
/// Pure rules of benefit plans, enrolments and claims (slice S1.44a Build item 3; FR-HRM-CMP-05, FR-XM-32). Nothing here has a number of its own: a plan's coverage is the
/// customer's data (<c>dependentsAllowed</c>, <c>maxDependents</c>, <c>levels</c>), premiums are entered amounts, and no insurance or provident rule is built in (AS-4).
/// Money is decimal rounded half away from zero to four places.
/// </summary>
public static class BenefitRules
{
    public const string Medical = "medical";
    public const string LifeInsurance = "life_insurance";
    public const string OtherInsurance = "other_insurance";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> Kinds = [Medical, LifeInsurance, OtherInsurance, Other];

    // Claim statuses (the data design's list).
    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Paid = "paid";

    public const string KindUnknown = "errors.hrm.benefit.kind_unknown";
    public const string CoverageInvalid = "errors.hrm.benefit.coverage_invalid";
    public const string DependentsNotAllowed = "errors.hrm.benefit.dependents_not_allowed";
    public const string TooManyDependents = "errors.hrm.benefit.too_many_dependents";
    public const string LevelUnknown = "errors.hrm.benefit.level_unknown";
    public const string AmountInvalid = "errors.hrm.benefit.amount_invalid";
    public const string OverClaimed = "errors.hrm.benefit.approved_over_claimed";
    public const string ReasonRequired = "errors.hrm.benefit.reason_required";
    public const string ReasonTooLong = "errors.hrm.benefit.reason_too_long";

    /// <summary>The coverage object of a plan: an object whose known keys have the right types. Other keys are the customer's own and are kept.</summary>
    public static string? CheckCoverage(JsonElement coverage)
    {
        if (coverage.ValueKind != JsonValueKind.Object)
        {
            return CoverageInvalid;
        }

        foreach (var p in coverage.EnumerateObject())
        {
            switch (p.Name)
            {
                case "dependentsAllowed" when p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False):
                case "maxDependents" when p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var n) || n < 0:
                case "levels" when p.Value.ValueKind != JsonValueKind.Array || p.Value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString())):
                    return CoverageInvalid;
            }
        }

        return BenefitLimits.Check(coverage);
    }

    /// <summary>The checks of an enrolment against its plan's coverage: dependants only where allowed and not more than the limit, and a level the plan lists (when it lists any).</summary>
    public static string? CheckEnrolment(JsonElement coverage, string? level, int dependants)
    {
        if (dependants > 0)
        {
            if (coverage.TryGetProperty("dependentsAllowed", out var allowed) && allowed.ValueKind == JsonValueKind.False)
            {
                return DependentsNotAllowed;
            }

            if (coverage.TryGetProperty("maxDependents", out var max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out var limit) && dependants > limit)
            {
                return TooManyDependents;
            }
        }

        if (coverage.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array && levels.GetArrayLength() > 0
            && (string.IsNullOrWhiteSpace(level) || !levels.EnumerateArray().Any(l => string.Equals(l.GetString(), level, StringComparison.Ordinal))))
        {
            return LevelUnknown;
        }

        return null;
    }

    /// <summary>A premium or claim amount: not negative, four places. Null stays null.</summary>
    public static decimal? Money(decimal? value) => value is null ? null : decimal.Round(value.Value, 4, MidpointRounding.AwayFromZero);

    /// <summary>Whether an amount can be paid in a currency with so many decimals: 12.345 of a currency with two has no coin (R-3545).</summary>
    public static bool Payable(decimal amount, int decimals) => decimal.Round(amount, Math.Clamp(decimals, 0, 4)) == amount;

    /// <summary>
    /// Whether an enrolment's premium is taken by a run (R-187): the enrolment is in force on the last day of the run's pay period (the same day the contribution
    /// engine freezes), with the end date excluded as everywhere else. An enrolment that starts or ends inside a period is therefore taken by exactly one period.
    /// </summary>
    public static bool PremiumDue(DateOnly validFrom, DateOnly? validTo, DateOnly periodEnd) => validFrom <= periodEnd && (validTo is null || validTo > periodEnd);

    /// <summary>The short number of a claim (G8, R-3317): the same on every page, in the notice and in the journal; it names nobody.</summary>
    public static string ClaimNo(Guid claimId) => "BEN-" + claimId.ToString("N")[^8..].ToUpperInvariant();

    /// <summary>Whether a decision needs its reason (G8): a refusal, and less than was claimed.</summary>
    public static bool NeedsReason(string decision, decimal claimed, decimal? approved) => decision == "reject" || approved < claimed;

    /// <summary>A claim decision: approve with an amount above zero that is not above the claim, or reject.</summary>
    public static string? CheckDecision(string decision, decimal claimed, decimal? approved) => decision switch
    {
        "approve" => approved is null or <= 0m ? AmountInvalid : approved > claimed ? OverClaimed : null,
        "reject" => null,
        _ => AmountInvalid,
    };
}
