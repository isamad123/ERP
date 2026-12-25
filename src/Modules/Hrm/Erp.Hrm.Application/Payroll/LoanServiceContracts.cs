using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>A loan type as written (slice S1.41 Build item 1, FR-HRM-LON-01). <see cref="RowVersion"/> is required to change one.</summary>
public sealed record LoanTypeRequest(
    Guid? CompanyId,
    string? Code,
    IReadOnlyDictionary<string, string>? NameI18n,
    string? Kind,
    Guid? PolicyId,
    Guid? DeductionComponentId,
    bool? IsActive,
    long? RowVersion);

/// <summary>The loan types service: create, change and retire (switch off); a type is never deleted.</summary>
public interface ILoanTypeService
{
    Task<PeopleResult> CreateAsync(LoanTypeRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid typeId, LoanTypeRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// An application for a loan, or its preview (FR-HRM-LON-02). The employment is the caller's own when it is not named (by id or, for HR, by employee number); the guarantor is named by id
/// or by employee number (the same company); the amount is salary-class data.
/// </summary>
public sealed record LoanApplicationRequest(
    Guid? EmploymentId,
    Guid? LoanTypeId,
    decimal? Principal,
    int? Installments,
    Guid? StartPeriodId,
    Guid? GuarantorEmploymentId,
    string? Reason,
    string? EmployeeNo = null,
    string? GuarantorEmployeeNo = null);

/// <summary>The date and payment reference of a disbursement (Q3: recorded by hand; S1.40 payment batches may carry it later).</summary>
public sealed record LoanDisbursementRequest(DateOnly? Date, string? Reference);

/// <summary>A repayment received outside payroll: an extra one, or the settlement of everything outstanding (Build item 5).</summary>
public sealed record LoanReceiptRequest(decimal? Amount, DateOnly? Date, string? Reference, bool? FullSettlement, string? Reason);

/// <summary>The loan services (slice S1.41 Build items 2, 3 and 5).</summary>
public interface ILoanService
{
    /// <summary>Checks the application and works out its schedule without saving anything.</summary>
    Task<PeopleResult> PreviewAsync(LoanApplicationRequest request, CancellationToken cancellationToken);

    /// <summary>Saves the application, numbers it and sends it for approval.</summary>
    Task<PeopleResult> ApplyAsync(LoanApplicationRequest request, CancellationToken cancellationToken);

    /// <summary>A loan with its type, schedule, ledger and balance, under the caller's field rules.</summary>
    Task<PeopleResult> DetailAsync(Guid loanId, CancellationToken cancellationToken);

    /// <summary>Cancels an approved loan that was not disbursed.</summary>
    Task<PeopleResult> CancelAsync(Guid loanId, CancellationToken cancellationToken);

    /// <summary>Records the payout of an approved loan.</summary>
    Task<PeopleResult> DisburseAsync(Guid loanId, LoanDisbursementRequest request, CancellationToken cancellationToken);

    /// <summary>Holds a received repayment for a second person.</summary>
    Task<PeopleResult> ReceiptAsync(Guid loanId, LoanReceiptRequest request, CancellationToken cancellationToken);
}

/// <summary>The loan reports (Build item 6, FR-HRM-LON-05, LON-07).</summary>
public interface ILoanReportService
{
    /// <summary>The open loans in the caller's data scope, with what is outstanding.</summary>
    Task<PeopleResult> OutstandingAsync(Guid? companyId, bool stayedBehind, int limit, int offset, CancellationToken cancellationToken);

    /// <summary>Per company: ledger total against disbursed less recovered, and the installments against the ledger; differences listed.</summary>
    Task<PeopleResult> ReconciliationAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>
    /// S1.75d (FR-HRM-LON-06, R-2054): per loan of a company the balances, the ledger movements and the interest charged between two dates, with the versions of the benchmark rate table in
    /// force. Facts only: no benefit and no tax is worked out, and no pay run reads this.
    /// </summary>
    Task<PeopleResult> BenefitFactsAsync(Guid? companyId, DateOnly? periodStart, DateOnly? periodEnd, CancellationToken cancellationToken);
}

/// <summary>An employee's request to change how a loan is repaid (FR-HRM-LON-04): <c>skipCount</c> for a skip, <c>newInstallments</c> for a restructure, nothing more for an early settlement.</summary>
public sealed record LoanChangeRequestBody(Guid? LoanId, string? Kind, int? SkipCount, int? NewInstallments, string? Reason);

/// <summary>HR's hold, release or move of one installment (FR-HRM-LON-04); the reason is required, <c>PayPeriodId</c> only for a move.</summary>
public sealed record LoanInstallmentAdjustBody(string? Action, string? Reason, Guid? PayPeriodId);

/// <summary>Loan changes (slice S1.75c item 6): the employee's request that goes to approval, and HR's hold, release or move of one installment, each with its audit.</summary>
public interface ILoanChangeService
{
    /// <summary>Asks to skip, restructure or settle early one's own active loan (202, the request waits on route <c>hrm.loan_change</c>).</summary>
    Task<PeopleResult> RequestAsync(LoanChangeRequestBody request, CancellationToken cancellationToken);

    /// <summary>Holds, releases or moves one installment of a loan in the caller's scope that is not the caller's own.</summary>
    Task<PeopleResult> AdjustAsync(Guid loanId, Guid installmentId, LoanInstallmentAdjustBody request, CancellationToken cancellationToken);
}
