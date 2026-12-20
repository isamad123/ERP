namespace Erp.Hrm.Application.Compliance;

/// <summary>
/// The compliance risk dashboard's categories and the facts each one reads (slice S1.75c item 8, FR-HRM-CPL-03). Pure and shared by the service and its tests. No statutory value is here:
/// the flags are the ones the payroll validation raised from the customer's own rules, the contract end is the employment's own date, the filing is the customer's own obligation.
/// </summary>
public static class ComplianceRiskRules
{
    public const string MinimumWage = "minimum_wage";
    public const string MissingStatutoryId = "missing_statutory_id";
    public const string MissingRegistration = "missing_registration";
    public const string ExpiredContract = "expired_contract";
    public const string OverdueFiling = "overdue_filing";

    /// <summary>The categories in the order the dashboard shows them.</summary>
    public static IReadOnlyList<string> Categories { get; } = [MinimumWage, MissingStatutoryId, MissingRegistration, ExpiredContract, OverdueFiling];

    /// <summary>The validation flags of a pay run's employee that put the employee in a flag-based category (an accepted flag, <c>accepted:…</c>, is still a risk: it was seen and accepted, not solved).</summary>
    public static IReadOnlyList<string> FlagsOf(string category) => category switch
    {
        MinimumWage => ["below_minimum_wage", "below_minimum_wage_blocking", "minimum_wage_unknown"],
        MissingStatutoryId => ["missing_statutory_id", "missing_tax_id"],
        MissingRegistration => ["contribution_not_registered", "contribution_component_missing"],
        _ => [],
    };

    /// <summary>The flag as the run stores it, without the acceptance prefix.</summary>
    public static string Bare(string flag)
    {
        ArgumentNullException.ThrowIfNull(flag);
        const string prefix = "accepted:";
        return flag.StartsWith(prefix, StringComparison.Ordinal) ? flag[prefix.Length..] : flag;
    }

    /// <summary>The categories one employee's flags fall in.</summary>
    public static IReadOnlyList<string> CategoriesOf(IEnumerable<string> flags)
    {
        ArgumentNullException.ThrowIfNull(flags);
        var bare = flags.Select(Bare).ToHashSet(StringComparer.Ordinal);
        return [.. Categories.Where(c => FlagsOf(c).Any(bare.Contains))];
    }

    /// <summary>Whether a current employment's contract has run out: an end date before the company's day while the employment is still current.</summary>
    public static bool ContractExpired(DateOnly? expectedEnd, string status, DateOnly today) =>
        expectedEnd is { } end && end < today && status is "active" or "on_notice";

    /// <summary>Days an open filing is past its due date (0 when not late).</summary>
    public static int DaysOverdue(DateOnly due, DateOnly today) => due < today ? today.DayNumber - due.DayNumber : 0;
}
