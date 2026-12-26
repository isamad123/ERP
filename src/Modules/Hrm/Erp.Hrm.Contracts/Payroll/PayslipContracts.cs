namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions of payslips and the payroll reports (slice S1.40b, CR-094 S1.40b detail; FR-HRM-PAY-28, -29, FR-HRM-DOC-08, GHR-06). The generated reads of the payslip tables are closed, so
/// their codes are declared here (permissions.json). A person's own payslips need no permission: the employment is always the signed-in user's (<c>UserRef</c>), like the portal. Every one is sensitive.
/// </summary>
public static class PayslipPermissions
{
    /// <summary>A person's own payslips and slip password: the generated read of one's own pay results (the employee role holds it with the own data scope).</summary>
    public const string OwnRead = "hrm.pay_results.read";

    /// <summary>Read every payslip of the people in the caller's data scope (also with the salary field class, GHR-06) and a run's generation and delivery status.</summary>
    public const string ReadAll = "hrm.pay.payslip.read_all";

    /// <summary>Make the payslips of a finalized run (the job runs as the person who asked).</summary>
    public const string Generate = "hrm.pay.payslip.generate";

    /// <summary>Send a payslip's notice again.</summary>
    public const string Resend = "hrm.pay.payslip.resend";

    /// <summary>The payroll reports of a run (register, component summary, bank advice, costing, employer cost, headcount reconciliation, tax and statutory summaries); amounts also need the salary field class.</summary>
    public const string ReportsRead = "hrm.pay_reports.read";

    /// <summary>Every code declared in permissions.json for the payslip services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [ReadAll, Generate, Resend, ReportsRead];
}

/// <summary>Event types and names of the payslip services (ids only; the e-mail text never carries an amount).</summary>
public static class PayslipEvents
{
    /// <summary>The owner type of a payslip's files in the file store: the pay result (the template entity type of the kind <c>payslip</c>).</summary>
    public const string OwnerType = "hrm.pay_results";

    /// <summary>The code of the payslip template (kind <c>payslip</c>, entity <c>hrm.pay_results</c>).</summary>
    public const string TemplateCode = "payslip";

    /// <summary>S1.82a (CR-201, R-2107): the code of the early salary slip, "early payment, provisional" (same kind and entity).</summary>
    public const string EarlyTemplateCode = "payslip_early";

    public const string Generated = "hrm.payslips.generated";

    /// <summary>The employee is told a payslip is ready (notification catalogue; the event code contains <c>.payslip</c>, so the log withholds its text, GHR-06).</summary>
    public const string Available = "hrm.payslip.available";

    public const string GenerateJob = "hrm.payslips_generate";

    public const string EmailJob = "hrm.payslips_email";
}

/// <summary>The password rules of a protected payslip copy (setting <c>hrm.pay.slip_password_rule</c>).</summary>
public static class PayslipPasswordRules
{
    public const string UserSet = "user_set";

    public const string IdDigitsBirthYear = "id_digits_birth_year";
}

/// <summary>Ask for the payslips of a run to be made; with <see cref="Regenerate"/> an employee who has one gets a new version, otherwise only the missing ones are made.</summary>
public sealed record PayslipGenerateRequest(bool Regenerate = false, Guid? EmploymentId = null);

/// <summary>The employee's own slip password (rule <c>user_set</c>); the answer never carries it.</summary>
public sealed record PayslipPasswordRequest(string Password);

/// <summary>The content of a payslip PDF, protected or not.</summary>
public sealed record PayslipFile(string FileName, byte[] Content, bool Protected);

/// <summary>A refusal of the payslip services (localization keys, <c>Localization/pay.*.json</c>).</summary>
public static class PayslipErrors
{
    public const string RunNotFinal = "errors.hrm.payslip.run_not_final";
    public const string NoTemplate = "errors.hrm.payslip.no_template";
    public const string NoPayslips = "errors.hrm.payslip.none";
    public const string PasswordNotSet = "errors.hrm.payslip.password_not_set";
    public const string PasswordTooShort = "errors.hrm.payslip.password_too_short";
    public const string PasswordInvalid = "errors.hrm.payslip.password_invalid";
    public const string PasswordRuleNotUserSet = "errors.hrm.payslip.password_rule_not_user_set";
    public const string PasswordUnavailable = "errors.hrm.payslip.password_unavailable";
    public const string ProtectorUnavailable = "errors.hrm.payslip.protector_unavailable";
    public const string NoUser = "errors.hrm.payslip.no_user";
    public const string NoEmployment = "errors.hrm.payslip.no_employment";
    public const string Superseded = "errors.hrm.payslip.superseded";
    public const string ReportUnknown = "errors.hrm.payroll_report.unknown";
}

/// <summary>The codes of the payroll reports (slice S1.40b Build item 10, FR-HRM-PAY-29).</summary>
public static class PayrollReportCodes
{
    public const string Register = "register";
    public const string ComponentSummary = "component_summary";
    public const string BankAdvice = "bank_advice";
    public const string DepartmentCosting = "department_costing";
    public const string CostCentreCosting = "cost_centre_costing";
    public const string EmployerCost = "employer_cost";
    public const string HeadcountReconciliation = "headcount_reconciliation";
    public const string TaxSummary = "tax_summary";
    public const string StatutorySummary = "statutory_summary";

    public static IReadOnlyList<string> All { get; } =
        [Register, ComponentSummary, BankAdvice, DepartmentCosting, CostCentreCosting, EmployerCost, HeadcountReconciliation, TaxSummary, StatutorySummary];

    /// <summary>The export type of a report in the export centre (S1.16b): <c>hrm.rpt_pay_&lt;code&gt;</c>.</summary>
    public static string ExportType(string code) => "hrm.rpt_pay_" + code;
}
