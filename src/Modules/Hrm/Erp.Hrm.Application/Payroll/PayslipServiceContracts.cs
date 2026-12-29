using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>Payslips: making them for a finalized run, the status and delivery log, the employee's own list and downloads, the protected copy, the slip password and resending (slice S1.40b).</summary>
public interface IPayslipService
{
    /// <summary>Queues the job that makes the payslips of a locked or later run (the job runs as the person who asked).</summary>
    Task<PeopleResult> GenerateAsync(Guid runId, PayslipGenerateRequest request, CancellationToken cancellationToken);

    /// <summary>A run's employees with their current payslip and the delivery of its notice, in the caller's data scope (no amounts).</summary>
    Task<PeopleResult> RunStatusAsync(Guid runId, int limit, int offset, CancellationToken cancellationToken);

    /// <summary>One employment's payslips, newest first (read_all and the data scope).</summary>
    Task<PeopleResult> OfEmploymentAsync(Guid employmentId, CancellationToken cancellationToken);

    /// <summary>The signed-in employee's own payslips, newest first, of every employment they have had.</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    /// <summary>One payslip with its year-to-date totals and its delivery log.</summary>
    Task<PeopleResult> GetAsync(Guid payslipId, CancellationToken cancellationToken);

    /// <summary>The PDF as stored, or the password-protected copy; the body is a <see cref="PayslipFile"/>.</summary>
    Task<PeopleResult> FileAsync(Guid payslipId, bool protectedCopy, CancellationToken cancellationToken);

    Task<PeopleResult> ResendAsync(Guid payslipId, CancellationToken cancellationToken);

    /// <summary>The rule in force, whether the employee has set a slip password, and the shortest length (never the password).</summary>
    Task<PeopleResult> PasswordStatusAsync(CancellationToken cancellationToken);

    Task<PeopleResult> SetPasswordAsync(PayslipPasswordRequest request, CancellationToken cancellationToken);
}

/// <summary>The payroll reports of slice S1.40b (FR-HRM-PAY-29): read views of a run's results.</summary>
public interface IPayrollReportService
{
    /// <summary>The report codes the caller may open, with their column names.</summary>
    Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken);

    /// <summary>One report of one run: rows by the caller's data scope, totals, and whether amounts are hidden by field security.</summary>
    Task<PeopleResult> RunAsync(string code, Guid runId, int limit, int offset, CancellationToken cancellationToken);
}

/// <summary>Numbers of the exception report of payroll that are no rule of the company.</summary>
public static class PayExceptionRules
{
    /// <summary>How many days the report goes back when nobody names a period.</summary>
    public const int DefaultDays = 31;
}

/// <summary>The overridden payroll rules of a period, in the caller's scope (G7, B77, R-3766; FR-XM-32).</summary>
public interface IPayExceptionService
{
    Task<PeopleResult> ReadAsync(DateTimeOffset? since, DateTimeOffset? until, string? cursor, int limit, CancellationToken cancellationToken);
}
