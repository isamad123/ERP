namespace Erp.Hrm.Application.Employments;

/// <summary>One current employment of a person as the concurrency rules see it.</summary>
public sealed record CurrentEmployment(Guid Id, Guid CompanyId, string EmployeeType, bool IsPrimary);

/// <summary>
/// Pure rules of concurrent employments (slice S1.73a instalment 2; FR-HRM-EMP-13, R-956): a person may hold a second current employment in another company, or in the same
/// company with a different employee type, with exactly one main (primary) employment; nothing is combined across employments. The rules decide nothing about pay.
/// </summary>
public static class ConcurrencyRules
{
    public const string NoCurrent = "errors.hrm.employment.concurrent_no_current";
    public const string SameType = "errors.hrm.employment.concurrent_same_type";
    public const string NeedsPerson = "errors.hrm.employment.concurrent_needs_person";
    public const string Off = "errors.hrm.employment.concurrent_off";
    public const string NotSamePerson = "errors.hrm.employment.primary_other_person";
    public const string AlreadyPrimary = "errors.hrm.employment.primary_already";
    public const string NothingToChange = "errors.hrm.employment.primary_nothing_to_change";

    /// <summary>The refusal key for hiring one more employment of a person who holds <paramref name="current"/> ones, or null when it may go ahead.</summary>
    public static string? CheckNew(Guid company, string employeeType, IReadOnlyList<CurrentEmployment> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.Count == 0)
        {
            return NoCurrent;
        }

        return current.Any(c => c.CompanyId == company && string.Equals(c.EmployeeType, employeeType, StringComparison.OrdinalIgnoreCase)) ? SameType : null;
    }

    /// <summary>
    /// The refusal key for making <paramref name="target"/> the main employment among the person's <paramref name="current"/> employments, or null. The target must be one of
    /// them and not main already; with no other current employment there is nothing to choose.
    /// </summary>
    public static string? CheckPrimaryChange(CurrentEmployment target, IReadOnlyList<CurrentEmployment> current)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(current);
        if (current.All(c => c.Id != target.Id))
        {
            return NotSamePerson;
        }

        if (current.Count < 2)
        {
            return NothingToChange;
        }

        return target.IsPrimary ? AlreadyPrimary : null;
    }

    /// <summary>
    /// The employment that becomes the main one when the main one ends: the only other current one. With two or more others the choice is a person's, so nothing is chosen
    /// (null) and HR picks one through the approved change.
    /// </summary>
    public static Guid? SoleSurvivor(IReadOnlyList<CurrentEmployment> others)
    {
        ArgumentNullException.ThrowIfNull(others);
        return others.Count == 1 ? others[0].Id : null;
    }
}
