using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Expenses;

/// <summary>One transaction of a card statement as the importer sends it; the cardholder by the employment or by the employee number in the statement's company (R-2130).</summary>
public sealed record CardStatementLineInput(Guid? EmploymentId, DateOnly? Date, decimal? Amount, string? CurrencyCode, string? Merchant, string? Reference, string? EmployeeNo = null);

/// <summary>A card statement as the importer sends it (slice S1.75d, FR-HRM-EXP-08); <paramref name="PaidBy"/> says who pays the card issuer: company or employee, never assumed (R-2051).</summary>
public sealed record CardStatementInput(Guid? CompanyId, string? StatementRef, string? CardIssuer, string? CurrencyCode, DateOnly? PeriodStart, DateOnly? PeriodEnd, string? PaidBy, IReadOnlyList<CardStatementLineInput>? Lines);

/// <summary>An uploaded statement file: without columns the answer is its headers and a suggested mapping, with them its transactions. Nothing is stored.</summary>
public sealed record CardFileRequest(byte[] Content, string FileName, CardFileColumns? Columns, string? DateFormat);

/// <summary>The claim line a transaction is matched to by hand, or to ignore it a reason.</summary>
public sealed record CardMatchBody(Guid? ClaimLineId, string? Reason);

/// <summary>
/// Corporate card statements (slice S1.75d, FR-HRM-EXP-08, FR-XM-32): import a statement, match its transactions to expense claim lines by reference, amount and date (on their own
/// only when exactly one line fits), choose a claim line by hand, undo a match or ignore a transaction with a reason. Nobody matches a transaction of their own card.
/// </summary>
public interface ICardStatementService
{
    Task<PeopleResult> ImportAsync(CardStatementInput input, CancellationToken cancellationToken);

    /// <summary>Reads a CSV or Excel statement with the columns the person chose, for them to check before importing it.</summary>
    Task<PeopleResult> ReadFileAsync(CardFileRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> LinesAsync(Guid statementId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> RematchAsync(Guid statementId, CancellationToken cancellationToken);

    Task<PeopleResult> CandidatesAsync(Guid lineId, CancellationToken cancellationToken);

    Task<PeopleResult> MatchAsync(Guid lineId, CardMatchBody body, CancellationToken cancellationToken);

    Task<PeopleResult> UnmatchAsync(Guid lineId, CancellationToken cancellationToken);

    Task<PeopleResult> IgnoreAsync(Guid lineId, CardMatchBody body, CancellationToken cancellationToken);
}
