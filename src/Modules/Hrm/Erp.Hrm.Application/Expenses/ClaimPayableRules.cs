namespace Erp.Hrm.Application.Expenses;

/// <summary>The approved amount of a claim line under its reimbursement component, and whether the company paid it to the card issuer (slice S1.75d, R-2051).</summary>
public sealed record PayableLine(Guid? ComponentId, decimal Approved, bool CompanyPaid);

/// <summary>
/// What an approved claim still pays the employee (slice S1.75d, R-2058; FR-HRM-EXP-04, EXP-05, EXP-08): the approved lines, less the lines the company paid to the card issuer, less
/// the travel advance set against the claim; never below zero. Both payment routes (the payroll input and the expense payment run) use these rules and nothing else.
/// </summary>
public static class ClaimPayableRules
{
    /// <summary>The part of the claim the company paid to the card issuer.</summary>
    public static decimal CompanyPaid(IEnumerable<PayableLine> lines) => lines.Where(l => l.CompanyPaid).Sum(l => l.Approved);

    /// <summary>How much of an open travel advance is set against a claim: all of it, or as much as the claim would pay.</summary>
    public static decimal AdvanceToApply(decimal approvedTotal, decimal companyPaid, decimal openAdvance) =>
        Math.Max(0m, Math.Min(openAdvance, approvedTotal - companyPaid));

    public static decimal Payable(decimal approvedTotal, decimal companyPaid, decimal advanceApplied) => Math.Max(0m, approvedTotal - companyPaid - advanceApplied);

    /// <summary>
    /// The amount per reimbursement component: company-paid lines are left out and the advance is taken off the components in the order of their id, so the same claim always splits the
    /// same way. A component with nothing left is not in the answer. The amounts add up to <see cref="Payable"/> exactly. Lines without a component are the caller's to refuse.
    /// </summary>
    public static IReadOnlyDictionary<Guid, decimal> ByComponent(IEnumerable<PayableLine> lines, decimal advanceApplied)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var left = advanceApplied;
        var result = new Dictionary<Guid, decimal>();
        foreach (var g in lines.Where(l => !l.CompanyPaid && l.ComponentId is not null && l.Approved > 0m).GroupBy(l => l.ComponentId!.Value).OrderBy(g => g.Key))
        {
            var amount = g.Sum(l => l.Approved);
            var taken = Math.Min(left, amount);
            left -= taken;
            if (amount - taken > 0m)
            {
                result[g.Key] = amount - taken;
            }
        }

        return result;
    }
}
