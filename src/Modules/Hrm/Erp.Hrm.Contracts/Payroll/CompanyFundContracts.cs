namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions of the company-level funds of slice S1.54d (gap G10; CR-126 S1.54d detail b). Reading the years and their shares is the generated read of
/// <c>hrm.company_contributions</c>; the worker list is the generated read of <c>hrm.company_contribution_workers</c> (wages and shares also need the salary field class);
/// <see cref="Manage"/> enters and changes the base of a draft, cancels it and sends it back; <see cref="Approve"/> approves somebody else's base (FR-XM-32), works the year out
/// again, locks it (the accounting event, D-43) and reverses a locked year. Both sensitive.
/// </summary>
public static class CompanyFundPermissions
{
    public const string Read = "hrm.company_contributions.read";
    public const string WorkersRead = "hrm.company_contribution_workers.read";
    public const string Manage = "hrm.company_contributions.manage";
    public const string Approve = "hrm.company_contributions.approve";

    /// <summary>Every code declared in permissions.json for the fund services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Manage, Approve];
}

/// <summary>
/// Permissions of tax elections and the taxpayer class of slice S1.54d (gaps G11, G12; CR-126 S1.54d detail c, d). Reading is the generated read of each table (the earlier
/// years' figures and the class inputs are salary class); <see cref="Record"/> records an employee's written election with its proof and withdraws it while undecided;
/// verifying is the tax verifier's <see cref="TaxPermissions.Verify"/> (never the recorder, never the employee: FR-XM-32); <see cref="ClassEvaluate"/> evaluates the class of a
/// company's or one employee's tax year on demand (the daily job does it at the start of the year, a declaration decision on each change).
/// </summary>
public static class TaxElectionPermissions
{
    public const string Read = "hrm.tax_elections.read";
    public const string YearsRead = "hrm.tax_election_years.read";
    public const string Record = "hrm.tax_elections.record";
    public const string ClassRead = "hrm.taxpayer_class_records.read";
    public const string ClassEvaluate = "hrm.taxpayer_class_records.evaluate";

    /// <summary>Every code declared in permissions.json for these services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Record, ClassEvaluate];
}

/// <summary>Names of the S1.54d services.</summary>
public static class CompanyFundNames
{
    /// <summary>The daily job that records the taxpayer class of everyone whose tax rule has a class test and who has none for the current tax year.</summary>
    public const string ClassJob = "hrm.taxpayer_class_daily";
}
