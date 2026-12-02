using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Compensation;

/// <summary>The budget of an increment cycle worked out from its proposals (slice S1.44a, FR-HRM-CMP-02): decimal money, no float.</summary>
public sealed record IncrementBudget(decimal? Budget, decimal Committed, decimal InApproval, decimal Recommended, decimal? Left, bool Over);

/// <summary>
/// Pure rules of increment cycles (slice S1.44a Build item 2; FR-HRM-CMP-02, FR-XM-32). A raise is the difference between the proposed and the current amount of the
/// cycle's basis component; a percentage and an amount are two ways to say it (the percentage is worked out from the amount and the other way round, rounded half away
/// from zero to four places). The budget counts raises that are approved or applied (committed), those waiting for approval (in approval) and those recommended; a cycle
/// is over its budget when all of them together go beyond it, and an approval is blocked when the committed raises plus this one would (Q1) unless an exception is recorded.
/// Guidelines are the customer's data: a percentage per review rating, used only as a suggestion. No number is built in (AS-4).
/// </summary>
public static class IncrementRules
{
    // Cycle statuses (the data design's list).
    public const string CycleDraft = "draft";
    public const string CycleOpen = "open";
    public const string CycleInReview = "in_review";
    public const string CycleApproved = "approved";
    public const string CycleApplied = "applied";
    public const string CycleClosed = "closed";

    // Proposal statuses.
    public const string Proposed = "proposed";
    public const string Recommended = "recommended";
    public const string HrReviewed = "hr_reviewed";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Applied = "applied";

    public const string Required = "errors.data.required";
    public const string NegativeAmount = "errors.hrm.comp.increment_negative";
    public const string BelowCurrent = "errors.hrm.comp.increment_below_current";
    public const string PercentAndAmount = "errors.hrm.comp.increment_percent_or_amount";
    public const string GuidelinesInvalid = "errors.hrm.comp.guidelines_invalid";
    public const string CycleNotOpen = "errors.hrm.comp.cycle_not_open";
    public const string CycleState = "errors.hrm.comp.cycle_state";
    public const string ProposalState = "errors.hrm.comp.proposal_state";
    public const string OverBudget = "errors.hrm.comp.over_budget";
    public const string OwnIncrement = "errors.hrm.comp.increment_own";
    public const string ExceptionByMaker = "errors.hrm.comp.exception_by_maker";

    public static decimal Money(decimal value) => decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    /// <summary>The amount a percentage raise gives: current plus current times percent over a hundred, four places.</summary>
    public static decimal AmountFromPercent(decimal current, decimal percent) => Money(current + (current * percent / 100m));

    /// <summary>The percentage a raise is, or null when the current amount is not positive (never a guess).</summary>
    public static decimal? PercentFromAmount(decimal current, decimal proposed) =>
        current > 0 ? decimal.Round((proposed - current) / current * 100m, 4, MidpointRounding.AwayFromZero) : null;

    /// <summary>The raise of a proposal: proposed minus current (never below zero for a counted proposal).</summary>
    public static decimal Raise(decimal current, decimal proposed) => proposed - current;

    /// <summary>Checks a recommendation: exactly one of amount or percent, not negative, never below the current pay. Returns the amount, the percentage and the error key.</summary>
    public static (decimal? Amount, decimal? Percent, string? Error) Resolve(decimal current, decimal? amount, decimal? percent)
    {
        if (amount is not null && percent is not null)
        {
            return (null, null, PercentAndAmount);
        }

        if (amount is null && percent is null)
        {
            return (null, null, Required);
        }

        var value = amount is { } a ? Money(a) : AmountFromPercent(current, percent!.Value);
        if (value < 0)
        {
            return (null, null, NegativeAmount);
        }

        if (value < current)
        {
            return (null, null, BelowCurrent);
        }

        return (value, PercentFromAmount(current, value), null);
    }

    /// <summary>The budget position from the raises of a cycle's proposals by status.</summary>
    public static IncrementBudget Position(decimal? budget, IEnumerable<(string Status, decimal Raise)> proposals)
    {
        decimal committed = 0, inApproval = 0, recommended = 0;
        foreach (var (status, raise) in proposals)
        {
            switch (status)
            {
                case Approved or Applied: committed += raise; break;
                case HrReviewed: inApproval += raise; break;
                case Recommended: recommended += raise; break;
                default: break;
            }
        }

        var left = budget is { } b ? b - committed - inApproval - recommended : (decimal?)null;
        return new IncrementBudget(budget, committed, inApproval, recommended, left, left < 0);
    }

    /// <summary>True when approving a raise now would take the committed raises beyond the budget (no budget set: never).</summary>
    public static bool ExceedsBudget(decimal? budget, decimal committed, decimal raise) => budget is { } b && committed + raise > b;

    /// <summary>The next cycle status of an action, or null when the action is not allowed from the status.</summary>
    public static string? Move(string status, string action) => (status, action) switch
    {
        (CycleDraft, "open") => CycleOpen,
        (CycleOpen, "review") => CycleInReview,
        (CycleInReview, "reopen") => CycleOpen,
        (CycleInReview, "finalize") => CycleApproved,
        (CycleApproved, "reopen") => CycleOpen,
        (CycleDraft or CycleOpen or CycleInReview or CycleApproved or CycleApplied, "close") => CycleClosed,
        _ => null,
    };

    /// <summary>
    /// Checks the guidelines of a cycle (an object with a list <c>ratings</c> of <c>{rating, percent}</c>, percent from 0): null when valid. An empty object is valid (no suggestions).
    /// </summary>
    public static string? CheckGuidelines(JsonElement guidelines)
    {
        if (guidelines.ValueKind != JsonValueKind.Object)
        {
            return GuidelinesInvalid;
        }

        foreach (var property in guidelines.EnumerateObject())
        {
            if (property.Name != "ratings")
            {
                return GuidelinesInvalid;
            }

            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                return GuidelinesInvalid;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("rating", out var r) || r.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.GetString())
                    || !item.TryGetProperty("percent", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetDecimal(out var percent) || percent < 0 || !seen.Add(r.GetString()!))
                {
                    return GuidelinesInvalid;
                }
            }
        }

        return null;
    }

    /// <summary>The percentage the guidelines give a review rating, or null (no rating, no guideline for it).</summary>
    public static decimal? SuggestedPercent(JsonElement guidelines, string? rating)
    {
        if (string.IsNullOrWhiteSpace(rating) || guidelines.ValueKind != JsonValueKind.Object || !guidelines.TryGetProperty("ratings", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.TryGetProperty("rating", out var r) && string.Equals(r.GetString(), rating, StringComparison.Ordinal) && item.TryGetProperty("percent", out var p) && p.TryGetDecimal(out var percent))
            {
                return percent;
            }
        }

        return null;
    }

    public static string Text(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
