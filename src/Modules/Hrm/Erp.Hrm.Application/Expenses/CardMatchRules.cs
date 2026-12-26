namespace Erp.Hrm.Application.Expenses;

/// <summary>One card transaction as the matching rule sees it (slice S1.75d, FR-HRM-EXP-08).</summary>
public sealed record CardTransaction(Guid Id, Guid? EmploymentId, DateOnly Date, decimal Amount, string CurrencyCode, string? Reference)
{
    /// <summary>The same transaction (day, amount, currency; the same person, or a copy that names nobody and was decided on) is on another statement of the company too: perhaps the same purchase listed twice.</summary>
    public bool OnAnotherStatement { get; init; }
}

/// <summary>One expense claim line that could be matched: the amount and currency the person actually paid (the original ones when the line was converted).</summary>
public sealed record CardClaimLine(Guid LineId, Guid ClaimId, string ClaimNo, Guid EmploymentId, DateOnly Date, decimal Amount, string CurrencyCode);

/// <summary>One transaction matched to one claim line, and how.</summary>
public sealed record CardMatch(Guid TransactionId, Guid ClaimLineId, string Method);

/// <summary>
/// Matching corporate card transactions to expense claim lines by reference, amount and date (slice S1.75d, FR-HRM-EXP-08, R-2050). Pure rules, no number of their own: the date
/// tolerance is the company's setting <c>hrm.exp.card_match_days</c>. A pair is matched on its own only when it is the only one both ways: exactly one claim line fits the transaction
/// and no other transaction of the statement fits that line, because a match on a statement the company pays stops a reimbursement (R-2051). On such a statement the amount and the day are
/// not enough either: the transaction has to name the cardholder and be on no other statement, or it could stop the refund of somebody who paid in cash (R-2130). Everything else waits for a
/// person.
/// </summary>
public static class CardMatchRules
{
    public const string ByReference = "reference";
    public const string ByAmountDate = "amount_date";
    public const string Manual = "manual";

    public const string PaidByCompany = "company";
    public const string PaidByEmployee = "employee";

    public const string NoLines = "errors.hrm.card.no_lines";
    public const string TooManyLines = "errors.hrm.card.too_many_lines";
    public const string StatementExists = "errors.hrm.card.statement_exists";
    public const string LineNotMatchable = "errors.hrm.card.line_not_matchable";
    public const string ClaimLineTaken = "errors.hrm.card.claim_line_taken";
    public const string OwnCard = "errors.hrm.card.own_card";
    public const string NotUnmatched = "errors.hrm.card.not_unmatched";
    public const string NotMatched = "errors.hrm.card.not_matched";
    public const string PaidByRequired = "errors.hrm.card.paid_by_required";
    public const string ClaimFinished = "errors.hrm.card.claim_finished";
    public const string CardholderUnknown = "errors.hrm.card.cardholder_unknown";

    /// <summary>The most lines one import takes.</summary>
    public const int MaxLines = 2000;

    /// <summary>Whether the amount, the currency and (when the statement names the cardholder) the person agree. The sign counts: a refund never fits a claim line.</summary>
    public static bool Fits(CardTransaction transaction, CardClaimLine line)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(line);
        return (transaction.EmploymentId is null || line.EmploymentId == transaction.EmploymentId)
            && line.Amount == transaction.Amount && string.Equals(line.CurrencyCode, transaction.CurrencyCode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The matches of a statement: first by the claim number a transaction names, then the rest by amount and date; each step takes only pairs that are unique both ways.</summary>
    public static IReadOnlyList<CardMatch> MatchAll(IReadOnlyList<CardTransaction> transactions, IReadOnlyList<CardClaimLine> claimLines, int toleranceDays, bool companyPays)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(claimLines);
        var tolerance = Math.Max(0, toleranceDays);
        var byAmount = claimLines.ToLookup(l => l.Amount);
        var matches = new List<CardMatch>();
        var usedLines = new HashSet<Guid>();
        var done = new HashSet<Guid>();

        void Step(string method, Func<CardTransaction, CardClaimLine, bool> also, Func<CardTransaction, bool>? sure = null)
        {
            var pairs = (from t in transactions
                         where !done.Contains(t.Id)
                         from l in byAmount[t.Amount]
                         where !usedLines.Contains(l.LineId) && Fits(t, l) && also(t, l)
                         select (Transaction: t.Id, Line: l.LineId, Sure: sure is null || sure(t))).ToList();
            var perTransaction = pairs.GroupBy(p => p.Transaction).ToDictionary(g => g.Key, g => g.Count());
            var perLine = pairs.GroupBy(p => p.Line).ToDictionary(g => g.Key, g => g.Count());
            foreach (var (transaction, line, _) in pairs.Where(p => p.Sure && perTransaction[p.Transaction] == 1 && perLine[p.Line] == 1))
            {
                matches.Add(new CardMatch(transaction, line, method));
                done.Add(transaction);
                usedLines.Add(line);
            }

            if (method == ByReference)
            {
                // A transaction that names a claim it fits more than once is a person's to decide; it never falls through to another claim by amount and date.
                done.UnionWith(perTransaction.Keys);
            }
        }

        Step(ByReference, (t, l) => !string.IsNullOrWhiteSpace(t.Reference) && string.Equals(l.ClaimNo, t.Reference.Trim(), StringComparison.OrdinalIgnoreCase));
        Step(ByAmountDate, (t, l) => Math.Abs(l.Date.DayNumber - t.Date.DayNumber) <= tolerance, t => !companyPays || (t.EmploymentId is not null && !t.OnAnotherStatement));
        return matches;
    }
}
