using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Compensation;

/// <summary>What a benefit year allows and what was approved in it: <paramref name="To"/> is the first day of the next benefit year.</summary>
public sealed record BenefitYearLimit(decimal Amount, decimal Approved, DateOnly From, DateOnly To)
{
    public decimal Left => Math.Max(0m, Amount - Approved);
}

/// <summary>
/// The yearly limit of a benefit plan (G8, CR-236; FR-HRM-CMP-05, R-3312, R-3313). Pure, and without a number of its own: the plan's coverage holds the customer's values, <c>yearlyLimit</c> for everybody,
/// <c>yearlyLimits</c> by coverage level (it goes before the general one) and <c>limitYearStartMonth</c>, the month (1 to 12) the benefit year starts in. The limit counts the approved claims of a person in the
/// plan, their own and those for everybody they cover, whose date lies in the same benefit year.
/// </summary>
public static class BenefitLimits
{
    public const string Yearly = "yearlyLimit";
    public const string ByLevel = "yearlyLimits";
    public const string StartMonth = "limitYearStartMonth";

    public const string LimitInvalid = "errors.hrm.benefit.limit_invalid";
    public const string LimitYearMissing = "errors.hrm.benefit.limit_year_missing";
    public const string LimitLevelUnknown = "errors.hrm.benefit.limit_level_unknown";
    public const string OverLimit = "errors.hrm.benefit.over_yearly_limit";

    /// <summary>The limit keys of a coverage: amounts above zero, levels the plan lists, and the month the year starts in as soon as there is a limit.</summary>
    public static string? Check(JsonElement coverage)
    {
        var limited = false;
        if (Given(coverage, Yearly, out var yearly))
        {
            if (Amount(yearly) is not > 0m) { return LimitInvalid; }
            limited = true;
        }

        if (Given(coverage, ByLevel, out var byLevel))
        {
            if (byLevel.ValueKind != JsonValueKind.Object || byLevel.EnumerateObject().Any(p => Amount(p.Value) is not > 0m)) { return LimitInvalid; }
            var levels = Given(coverage, "levels", out var l) && l.ValueKind == JsonValueKind.Array ? l.EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal) : [];
            if (byLevel.EnumerateObject().Any(p => !levels.Contains(p.Name))) { return LimitLevelUnknown; }
            limited |= byLevel.EnumerateObject().Any();
        }

        var month = Given(coverage, StartMonth, out var m) ? Month(m) : null;
        return m.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && month is null ? LimitInvalid : limited && month is null ? LimitYearMissing : null;
    }

    /// <summary>The limit of a person's level, else the general one, else none.</summary>
    public static decimal? LimitOf(JsonElement coverage, string? level) =>
        level is not null && Given(coverage, ByLevel, out var byLevel) && byLevel.ValueKind == JsonValueKind.Object && byLevel.TryGetProperty(level, out var own) ? Amount(own)
        : Given(coverage, Yearly, out var yearly) ? Amount(yearly) : null;

    /// <summary>Whether the plan sets a limit for anybody.</summary>
    public static bool Limited(JsonElement coverage) => Given(coverage, StartMonth, out _) && (Given(coverage, Yearly, out _) || Given(coverage, ByLevel, out _));

    /// <summary>The benefit year a day lies in, or null when the plan has no start month.</summary>
    public static (DateOnly From, DateOnly To)? YearOf(JsonElement coverage, DateOnly day)
    {
        if (!Given(coverage, StartMonth, out var m) || Month(m) is not { } month)
        {
            return null;
        }

        var from = new DateOnly(day.Month >= month ? day.Year : day.Year - 1, month, 1);
        return (from, from.AddYears(1));
    }

    /// <summary>The limit on a day with what is approved already (<paramref name="approved"/>: date and amount of the person's approved and paid claims in the plan); null: the plan has none.</summary>
    public static BenefitYearLimit? On(JsonElement coverage, string? level, DateOnly day, IEnumerable<(DateOnly Date, decimal Amount)> approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        return LimitOf(coverage, level) is { } amount && YearOf(coverage, day) is var (from, to)
            ? new BenefitYearLimit(amount, approved.Where(a => a.Date >= from && a.Date < to).Sum(a => a.Amount), from, to)
            : null;
    }

    private static bool Given(JsonElement o, string name, out JsonElement value)
    {
        value = default;
        return o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }

    private static int? Month(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var m) && m is >= 1 and <= 12 ? m : null;

    /// <summary>An amount as a number or as digits in a text (the pages send digits), at most four places.</summary>
    private static decimal? Amount(JsonElement e)
    {
        decimal? value = e.ValueKind switch
        {
            JsonValueKind.Number when e.TryGetDecimal(out var n) => n,
            JsonValueKind.String when decimal.TryParse(e.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s) => s,
            _ => null,
        };
        return value is { } v && decimal.Round(v, 4) == v ? v : null;
    }
}

/// <summary>
/// How an approved claim is paid (G8, CR-236; R-3310): <c>outside</c> (the insurer or somebody else: nothing is paid or booked here and a person marks it paid), <c>payroll</c> (with the next salary) or
/// <c>payment_run</c> (a run that pays claims). The one rule of what a claim still pays stands here; both ways use it and nothing else, as <c>ClaimPayableRules</c> does for expense claims.
/// </summary>
public static class BenefitClaimPayment
{
    public const string Outside = "outside";
    public const string Payroll = "payroll";
    public const string PaymentRun = "payment_run";

    public static readonly IReadOnlyList<string> Ways = [Outside, Payroll, PaymentRun];

    public const string WayUnknown = "errors.hrm.benefit.paid_via_unknown";
    public const string ComponentRequired = "errors.hrm.benefit.claim_component_required";
    public const string ComponentUnusable = "errors.hrm.benefit.claim_component_unusable";
    public const string ComponentTaxed = "errors.hrm.benefit.claim_component_taxed";

    public static bool ByCompany(string? way) => way is Payroll or PaymentRun;

    /// <summary>What the company still pays for a claim: the approved amount of an approved claim it pays itself and that no payment settled yet; otherwise nothing.</summary>
    public static decimal StillPays(string status, string? way, string paymentStatus, decimal? approved) =>
        status == BenefitRules.Approved && ByCompany(way) && paymentStatus != "paid" ? approved ?? 0m : 0m;
}
