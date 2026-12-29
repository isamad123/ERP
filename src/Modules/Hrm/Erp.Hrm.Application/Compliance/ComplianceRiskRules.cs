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

    /// <summary>G6 (B43, R-3287): the check behind a category is switched off, so a count of zero says nothing.</summary>
    public const string NotSetUp = "not_set_up";

    /// <summary>R-3498: the minimum wage check is off in some of the companies in view: the count says nothing about their people.</summary>
    public const string NotSetUpSomewhere = "not_set_up_somewhere";

    /// <summary>G6: no payroll run in view was validated, so nothing was looked for yet.</summary>
    public const string NotChecked = "not_checked";

    /// <summary>G6: statutory numbers are checked, but nobody said which numbers are tax numbers, so those are not.</summary>
    public const string TaxIdNotSetUp = "tax_id_not_set_up";

    /// <summary>
    /// G6 (B43, R-3287): why a count of a flag category does not mean "nothing found", or null when it does. The minimum wage check is off in every company in view, or in some; no latest run of a pay group was validated; or the
    /// tax numbers are left out of the check of numbers.
    /// </summary>
    public static string? WhyUncertain(string category, int companies, int withoutMinimumWage, bool taxIdsNamed, int payGroups, int uncheckedPayGroups) => category switch
    {
        MinimumWage when companies > 0 && withoutMinimumWage == companies => NotSetUp,
        _ when payGroups == uncheckedPayGroups => NotChecked,
        MinimumWage when withoutMinimumWage > 0 => NotSetUpSomewhere,
        MissingStatutoryId when !taxIdsNamed => TaxIdNotSetUp,
        _ => null,
    };

    /// <summary>
    /// Whether a run was validated since it was calculated: it went on from there, or its stage log has a validation after the last calculation (R-3492). The marks on the employees prove nothing: a calculation and an
    /// exclusion write some of their own.
    /// </summary>
    public static bool Validated(string runStatus, IEnumerable<string> stages)
    {
        if (runStatus is not ("created" or "inputs_imported" or "calculated"))
        {
            return true;
        }

        return (stages ?? []).LastOrDefault(s => s is "validated" or "validation_failed" or "calculation_requested" or "recalculation_requested" or "calculation_incomplete" or "calculated") is "validated" or "validation_failed";
    }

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
