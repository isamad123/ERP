using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Choices;

/// <summary>
/// The names a form needs to choose a linked record from (gap part G2, R-2944 and R-3256): codes and names only, each asking the right that the form itself needs for the company, so that
/// no role is given the right to read the list behind it. No amount, no account number and nothing about a person is ever answered.
/// </summary>
public interface IFormChoiceService
{
    /// <summary>The deduction pay parts and the loan policies of a company, for a loan or advance type (FR-HRM-LON-01).</summary>
    Task<PeopleResult> LoanTypeAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>The pay parts of a company, for an expense category (FR-HRM-EXP-05).</summary>
    Task<PeopleResult> ExpenseCategoryAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>The company's own bank accounts by bank, title and currency, for a pay group (FR-HRM-PAY-23).</summary>
    Task<PeopleResult> PayGroupBankAccountsAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>The versions of the income tax rules, for the tax preview (FR-HRM-PAY-36).</summary>
    Task<PeopleResult> TaxRuleVersionsAsync(CancellationToken cancellationToken);
}
