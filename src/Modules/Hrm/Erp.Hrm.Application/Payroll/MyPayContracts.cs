using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The person's own pay for the phone (slice S1.68d Build item 18, R-1210; FR-HRM-MOB-80, MOB-81, PAY-40, MUX-09): one answer with the latest payslips, the breakdown and year to date of one
/// of them, the salary history when the caller's role may read it, their loans and advances, their expense claims, their tax certificates and the company's phone settings for pay. Read only:
/// no business rule is added (MOB-02, GHR-12). The employment is always the caller's own; another person's is "not found". Every amount follows field security (the salary class).
/// </summary>
public interface IMyPayService
{
    /// <summary>The pay summary of the caller's own employment; <paramref name="payslipId"/> picks the payslip whose breakdown is shown (the latest when absent).</summary>
    Task<PeopleResult> SummaryAsync(Guid? employmentId, Guid? payslipId, CancellationToken cancellationToken);
}

/// <summary>The pure rules of the own-pay read (slice S1.68d): how many rows, which section a payslip line belongs to and the two phone settings. No pay rule of its own.</summary>
public static class MyPayRules
{
    /// <summary>Payslips listed (two years of monthly slips).</summary>
    public const int PayslipLimit = 24;

    /// <summary>Loans and advances listed, newest first.</summary>
    public const int LoanLimit = 20;

    /// <summary>Expense claims listed, newest first.</summary>
    public const int ClaimLimit = 20;

    /// <summary>The largest value of <c>hrm.mobile.cache_payroll_minutes</c> (the setting's own range).</summary>
    public const int CacheMinutesMax = 60;

    /// <summary>The largest value of <c>hrm.mobile.payroll_idle_mask_seconds</c>.</summary>
    public const int IdleSecondsMax = 600;

    /// <summary>
    /// The section of a payslip line by its component kind, as the payslip PDF groups them (S1.40b <c>PayslipTemplateData</c>): earnings, deductions, the employer's contributions only
    /// when the company shows the employer cost on payslips, and the rest (reimbursements, informational lines). Null: the line is not shown.
    /// </summary>
    public static string? Section(string kind, bool showEmployer) => kind switch
    {
        "earning" => "earnings",
        "deduction" => "deductions",
        "employer_contribution" => showEmployer ? "employer" : null,
        "reimbursement" or "informational" => "others",
        _ => null,
    };

    /// <summary>A whole-number phone setting read safely: a missing, unreadable or negative value is 0 (not set), and a value is never above <paramref name="max"/>.</summary>
    public static int Whole(JsonElement value, int max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? Math.Clamp(n, 0, max) : 0;
}
