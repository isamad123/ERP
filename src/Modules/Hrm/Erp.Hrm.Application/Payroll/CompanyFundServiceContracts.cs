using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>A year of a company fund as the company's finance enters it (S1.54d G10): the fund (the company_fund policy's code), the financial year, the base and its source and proof.</summary>
public sealed record CompanyFundInput(
    Guid? CompanyId, string? FundCode, DateOnly? PeriodStart, DateOnly? PeriodEnd, string? BaseKind, decimal? BaseAmount, string? CurrencyCode, string? BaseSource,
    IReadOnlyList<Guid>? FileIds, long? RowVersion);

/// <summary>A reason (sending back, cancelling, reversing).</summary>
public sealed record CompanyFundReason(string? Reason);

/// <summary>The company fund services (S1.54d G10). Every method checks its permission, the company's grant and the salary class of the worker amounts.</summary>
public interface ICompanyFundService
{
    Task<PeopleResult> ListAsync(Guid? companyId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> WorkersAsync(Guid id, bool eligibleOnly, int page, int pageSize, CancellationToken cancellationToken);

    Task<PeopleResult> PayableAsync(Guid? companyId, DateOnly? endFrom, DateOnly? endTo, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(CompanyFundInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeAsync(Guid id, CompanyFundInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ApproveAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> RecalculateAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ReturnAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken);

    Task<PeopleResult> LockAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ReverseAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken);
}

/// <summary>An election as recorded (S1.54d G11): the tax year, kind, proof files, a note and the earlier years' figures.</summary>
public sealed record TaxElectionInput(int? TaxYear, string? Kind, IReadOnlyList<Guid>? FileIds, string? Note, IReadOnlyList<TaxElectionYearInput>? Years);

/// <summary>One earlier year: its taxable income and (for the average-rate election) its tax.</summary>
public sealed record TaxElectionYearInput(int? TaxYear, decimal? TaxableIncome, decimal? Tax);

/// <summary>The verifier's decision: <c>verify</c> or <c>reject</c> (with a reason).</summary>
public sealed record TaxElectionDecision(string? Decision, string? Reason);

/// <summary>On-demand class evaluation: a company's current employees, or one employment.</summary>
public sealed record TaxClassEvaluateInput(Guid? CompanyId, Guid? EmploymentId);

/// <summary>The tax election and taxpayer class services (S1.54d G11, G12).</summary>
public interface ITaxElectionService
{
    Task<PeopleResult> ListAsync(Guid? companyId, int? taxYear, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> ForEmploymentAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RecordAsync(Guid employmentId, TaxElectionInput input, CancellationToken cancellationToken);

    Task<PeopleResult> DecideAsync(Guid id, TaxElectionDecision decision, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ClassesAsync(Guid? companyId, int? taxYear, Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> EvaluateClassesAsync(TaxClassEvaluateInput input, CancellationToken cancellationToken);
}
