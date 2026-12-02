namespace Erp.Hrm.Application.Payroll;

/// <summary>One line of a saved result as the limit checks read it: the component's code and kind, the amount, whether it is an arrears line, and its version's flags.</summary>
public sealed record LimitLine(string Code, string Kind, decimal Amount, bool Arrears, IReadOnlyDictionary<string, bool> Flags);

/// <summary>The outcome of the deduction limit (S1.54b G8): the counted deductions, the gross earnings, the share that applied, and whether the limit was passed.</summary>
public sealed record DeductionLimitOutcome(decimal Deductions, decimal Gross, decimal Percent, bool Above);

/// <summary>The outcome of the minimum-wage check (S1.54b G9): the wage counted, the minimum it was compared with, and whether the wage is below it.</summary>
public sealed record MinimumWageOutcome(decimal Wage, decimal Minimum, bool Below);

/// <summary>
/// The pure rules of the deduction limit and the minimum-wage check (slice S1.54 part b, gaps G8 and G9; CR-126 S1.54b detail; FR-HRM-PAY-11). Every number is the customer's
/// or a country pack's setting (no product value; a zero or empty setting means no check): the largest share of gross earnings the counted deductions may take, the higher
/// share when a listed component is in the pay, the components the limit does not count, the minimum wage table, the component flag of the wage and the part-month convention.
/// </summary>
public static class PayLimitRules
{
    public const string Off = "off";
    public const string Warn = "warn";
    public const string Block = "block";

    /// <summary>The part-month conventions of the minimum-wage check: the minimum scaled by paid days over the period's calendar days, or compared in full.</summary>
    public const string ProrationPaidDays = "paid_days";
    public const string ProrationNone = "none";

    /// <summary>The run kinds the deduction limit and the minimum-wage check apply to (review S1.54b finding 3): regular runs only.</summary>
    public static bool AppliesTo(string runKind) => runKind == Erp.Hrm.Contracts.Payroll.PayRunKinds.Regular;

    /// <summary>
    /// The deduction limit of one employee's result: deductions are the deduction lines whose component is not excluded; gross is the earning lines (arrears included,
    /// both sides alike); the share is <paramref name="higherPercent"/> when it is set and a line of a listed component is in the pay, else <paramref name="percent"/>.
    /// Above when the deductions times 100 exceed the share times gross (exact; a result with no gross and any counted deduction is above). Null when no share is set.
    /// </summary>
    public static DeductionLimitOutcome? DeductionLimit(
        IReadOnlyList<LimitLine> lines, IReadOnlyCollection<string> excluded, IReadOnlyCollection<string> higherComponents, decimal percent, decimal higherPercent)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(excluded);
        ArgumentNullException.ThrowIfNull(higherComponents);
        var higher = higherPercent > 0m && lines.Any(l => l.Amount != 0m && higherComponents.Contains(l.Code, StringComparer.OrdinalIgnoreCase));
        var share = higher ? higherPercent : percent;
        if (share <= 0m)
        {
            return null;
        }

        var deductions = lines.Where(l => l.Kind == "deduction" && !excluded.Contains(l.Code, StringComparer.OrdinalIgnoreCase)).Sum(l => l.Amount);
        var gross = lines.Where(l => l.Kind == "earning").Sum(l => l.Amount);
        return new DeductionLimitOutcome(deductions, gross, share, deductions > 0m && deductions * 100m > share * gross);
    }

    /// <summary>
    /// The minimum-wage check of one employee's result: the wage is this period's own earning lines (never an arrears line) whose component version carries
    /// <paramref name="componentFlag"/> (every earning line when the flag is empty); the minimum is the monthly figure, scaled by paid days over the period's calendar
    /// days under <see cref="ProrationPaidDays"/> (to four places), compared in full under <see cref="ProrationNone"/>. Below when the wage is less than the minimum.
    /// </summary>
    public static MinimumWageOutcome MinimumWage(IReadOnlyList<LimitLine> lines, string? componentFlag, decimal monthlyMinimum, string proration, decimal paidDays, int periodDays)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var wage = lines.Where(l => l.Kind == "earning" && !l.Arrears
                                    && (string.IsNullOrWhiteSpace(componentFlag) || (l.Flags.TryGetValue(componentFlag.Trim(), out var on) && on)))
            .Sum(l => l.Amount);
        var minimum = proration == ProrationNone || periodDays <= 0
            ? monthlyMinimum
            : PayRounding.Internal(monthlyMinimum * Math.Clamp(paidDays, 0m, periodDays) / periodDays);
        return new MinimumWageOutcome(wage, minimum, wage < minimum);
    }
}
