using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The parameters of a <c>bonus</c> policy version (slice S1.34b's policy type; slice S1.39b Build item 7): the component that pays it, how it is worked out (a fixed
/// amount, a percent or a multiple of a component of the employee's pay), the minimum service, the tax treatment code and whether it is paid with the regular run or in
/// an off-cycle bonus run. Every number is the customer's own entry: no default (AS-4).
/// </summary>
public sealed record BonusPolicy(
    string BonusKind, string ComponentCode, string Basis, decimal? Amount, decimal? Percent, decimal? Multiple, string? BasisComponentCode, int? MinServiceMonths,
    string? TaxTreatment, string RunKind)
{
    public const string PolicyType = "bonus";
    public const string FixedAmount = "fixed_amount";
    public const string PercentOfComponent = "percent_of_component";
    public const string MultipleOfComponent = "multiple_of_component";
    public const string Regular = "regular";
    public const string OffCycle = "off_cycle";

    /// <summary>Reads the parameters (the schema of <c>policy-types.json</c> has checked their shape); null when a value the basis needs is missing.</summary>
    public static BonusPolicy? Read(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static decimal? Number(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
        static int? Whole(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
        var policy = new BonusPolicy(
            Text(p, "bonusKind") ?? string.Empty, Text(p, "componentCode") ?? string.Empty, Text(p, "basis") ?? string.Empty, Number(p, "amount"), Number(p, "percent"),
            Number(p, "multiple"), Text(p, "basisComponentCode"), Whole(p, "minServiceMonths"), Text(p, "taxTreatment"), Text(p, "runKind") ?? string.Empty);
        return policy.Problem() is null ? policy : null;
    }

    /// <summary>What the policy lacks for its basis (a key), or null.</summary>
    public string? Problem() => Basis switch
    {
        _ when ComponentCode.Length == 0 || RunKind is not (Regular or OffCycle) => BonusRules.PolicyInvalid,
        FixedAmount when Amount is null => BonusRules.PolicyInvalid,
        PercentOfComponent when Percent is null || string.IsNullOrEmpty(BasisComponentCode) => BonusRules.PolicyInvalid,
        MultipleOfComponent when Multiple is null || string.IsNullOrEmpty(BasisComponentCode) => BonusRules.PolicyInvalid,
        FixedAmount or PercentOfComponent or MultipleOfComponent => null,
        _ => BonusRules.PolicyInvalid,
    };
}

/// <summary>One employee's bonus in a batch: the amount (rounded to the currency's minor unit) and how it was worked out, or the problem that leaves the employee out.</summary>
public sealed record BonusLine(Guid EmploymentId, decimal? Amount, decimal? BasisAmount, string? Problem, string Explanation);

/// <summary>The bonus of one employee (slice S1.39b Build item 7; FR-HRM-PAY-08): pure, decimal, no number of its own.</summary>
public static class BonusRules
{
    private const string P = "errors.hrm.pay.bonus.";
    public const string PolicyInvalid = P + "policy_invalid";
    public const string NotCovered = P + "not_covered";
    public const string ServiceShort = P + "service_short";
    public const string NoCompensation = P + "no_compensation";
    public const string BasisNotFixed = P + "basis_not_fixed";
    /// <summary>S1.75b (R-2066): the basis component is agreed in another currency than the pay group's; a bonus never converts it.</summary>
    public const string BasisCurrency = P + "basis_currency";
    public const string OwnPay = P + "own_pay";
    public const string Excluded = P + "excluded";

    /// <summary>Every key a batch line can carry (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> LineProblems { get; } = [NotCovered, ServiceShort, NoCompensation, BasisNotFixed, BasisCurrency, OwnPay, Excluded];

    /// <summary>Whole months of service from the joining date to the day (a month counts once the same day of the month is reached).</summary>
    public static int ServiceMonths(DateOnly joined, DateOnly on)
    {
        if (on < joined)
        {
            return 0;
        }

        var months = ((on.Year - joined.Year) * 12) + on.Month - joined.Month;
        var anniversary = joined.AddMonths(months);
        return anniversary > on ? months - 1 : months;
    }

    /// <summary>
    /// The amount: a fixed amount; or the basis component's monthly amount on the day (<paramref name="basisAmount"/>, the employee's own line, else the structure's default)
    /// times the percent over 100, or times the multiple. Rounded to <paramref name="decimals"/> places by <paramref name="roundingMode"/>.
    /// Worked example (fictional): percent 50 of BASIC 80,000 = 40,000; multiple 1.5 of BASIC 80,000 = 120,000.
    /// </summary>
    public static BonusLine Line(Guid employmentId, BonusPolicy policy, DateOnly joined, DateOnly asOf, decimal? basisAmount, bool basisIsPercent, int decimals, string roundingMode)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.MinServiceMonths is { } min && ServiceMonths(joined, asOf) < min)
        {
            return new BonusLine(employmentId, null, null, ServiceShort, Invariant($"{ServiceMonths(joined, asOf)} months of service on {asOf:yyyy-MM-dd}, at least {min} needed"));
        }

        decimal exact;
        string text;
        switch (policy.Basis)
        {
            case BonusPolicy.FixedAmount:
                exact = policy.Amount!.Value;
                text = Invariant($"fixed amount {exact}");
                break;
            default:
                if (basisIsPercent)
                {
                    return new BonusLine(employmentId, null, null, BasisNotFixed, Invariant($"{policy.BasisComponentCode} is a percent of other pay, not an amount"));
                }

                if (basisAmount is not { } basis)
                {
                    return new BonusLine(employmentId, null, null, NoCompensation, Invariant($"no {policy.BasisComponentCode} in the pay in force on {asOf:yyyy-MM-dd}"));
                }

                exact = policy.Basis == BonusPolicy.PercentOfComponent ? PayRounding.Internal(basis * policy.Percent!.Value / 100m) : PayRounding.Internal(basis * policy.Multiple!.Value);
                text = policy.Basis == BonusPolicy.PercentOfComponent
                    ? Invariant($"{policy.Percent}% of {policy.BasisComponentCode} {basis} = {exact}")
                    : Invariant($"{policy.Multiple} x {policy.BasisComponentCode} {basis} = {exact}");
                if (policy.Basis == BonusPolicy.PercentOfComponent || policy.Basis == BonusPolicy.MultipleOfComponent)
                {
                    var rounded = PayRounding.Line(exact, decimals, PayRounding.Mode(roundingMode));
                    return new BonusLine(employmentId, rounded, basis, null, rounded == exact ? text : Invariant($"{text}, rounded {rounded}"));
                }

                break;
        }

        return new BonusLine(employmentId, PayRounding.Line(exact, decimals, PayRounding.Mode(roundingMode)), null, null, text);
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
