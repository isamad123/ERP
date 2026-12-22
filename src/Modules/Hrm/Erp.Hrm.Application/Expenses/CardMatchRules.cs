namespace Erp.Hrm.Application.Expenses;

/// <summary>One card transaction as the matching rule sees it (slice S1.75c, FR-HRM-EXP-08).</summary>
public sealed record CardTransaction(Guid Id, Guid? EmploymentId, DateOnly Date, decimal Amount, string CurrencyCode, string? Reference);

/// <summary>One expense claim line that could be matched: the amount and currency the person actually paid (the original ones when the line was converted).</summary>
public sealed record CardClaimLine(Guid LineId, Guid ClaimId, string ClaimNo, Guid EmploymentId, DateOnly Date, decimal Amount, string CurrencyCode);

/// <summary>The outcome of matching one transaction: a method and the one claim line, or the candidates left for a person to choose from.</summary>
public sealed record CardMatch(string? Method, Guid? ClaimLineId, IReadOnlyList<Guid> Candidates);

/// <summary>
/// Matching a corporate card transaction to an expense claim line by reference, amount and date (slice S1.75c, FR-HRM-EXP-08). Pure rules, no number of their own: the date
/// tolerance is the company's setting <c>hrm.exp.card_match_days</c>. A transaction is matched on its own only when exactly one claim line fits.
/// </summary>
public static class CardMatchRules
{
    public const string ByReference = "reference";
    public const string ByAmountDate = "amount_date";
    public const string Manual = "manual";

    public const string NoLines = "errors.hrm.card.no_lines";
    public const string TooManyLines = "errors.hrm.card.too_many_lines";
    public const string StatementExists = "errors.hrm.card.statement_exists";
    public const string LineNotMatchable = "errors.hrm.card.line_not_matchable";
    public const string ClaimLineTaken = "errors.hrm.card.claim_line_taken";
    public const string OwnCard = "errors.hrm.card.own_card";
    public const string NotUnmatched = "errors.hrm.card.not_unmatched";
    public const string NotMatched = "errors.hrm.card.not_matched";

    /// <summary>The most lines one import takes.</summary>
    public const int MaxLines = 2000;

    /// <summary>The claim lines this transaction may be matched to, by the reference first and then by amount and date; the cardholder, when the statement names one, must be the claim's person.</summary>
    public static CardMatch Match(CardTransaction transaction, IReadOnlyList<CardClaimLine> claimLines, int toleranceDays)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(claimLines);
        var fits = claimLines.Where(l => (transaction.EmploymentId is null || l.EmploymentId == transaction.EmploymentId)
            && l.Amount == transaction.Amount && string.Equals(l.CurrencyCode, transaction.CurrencyCode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(transaction.Reference))
        {
            var reference = transaction.Reference.Trim();
            var byReference = fits.Where(l => string.Equals(l.ClaimNo, reference, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byReference.Count > 0)
            {
                return Decide(byReference, ByReference);
            }
        }

        var tolerance = Math.Max(0, toleranceDays);
        var byDate = fits.Where(l => Math.Abs(l.Date.DayNumber - transaction.Date.DayNumber) <= tolerance).ToList();
        return Decide(byDate, ByAmountDate);
    }

    private static CardMatch Decide(List<CardClaimLine> candidates, string method) =>
        candidates.Count == 1 ? new CardMatch(method, candidates[0].LineId, [candidates[0].LineId]) : new CardMatch(null, null, candidates.Select(c => c.LineId).ToList());
}
