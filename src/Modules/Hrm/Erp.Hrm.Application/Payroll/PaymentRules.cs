using System.Globalization;
using Erp.BuildingBlocks.Domain.Texts;
using Erp.Hrm.Application.Employments;

namespace Erp.Hrm.Application.Payroll;

/// <summary>One payment account of an employment as the split sees it: its row, priority, kind and value.</summary>
public sealed record SplitAccount(Guid AccountId, int Priority, string Kind, decimal? Value);

/// <summary>One line the split makes: the account, the amount (already rounded to the currency's minor unit) and how it came about.</summary>
public sealed record SplitLine(Guid AccountId, decimal Amount, string Note);

/// <summary>The outcome of splitting one result's net: its lines, and the reason there are none when there is no payable net.</summary>
public sealed record SplitPlan(IReadOnlyList<SplitLine> Lines, string? Problem)
{
    public decimal Total => Lines.Sum(l => l.Amount);
}

/// <summary>
/// Splitting net pay over an employment's payment accounts (slice S1.40a Build item 1; FR-HRM-PAY-24). The accounts are taken by priority; a percent is of the net, an amount is
/// fixed, and the remainder account takes what is left. A percent or an amount that would take more than what is left is capped at what is left (note <c>capped</c>), so the lines
/// always add up to the net exactly; a line of nothing is never made. Money is decimal and rounded to the currency's minor unit (away from zero at the half), the last
/// amount absorbing the rounding remainder (the remainder account), so nothing is lost or created.
/// </summary>
public static class PaymentSplitRules
{
    public const string NoInstruction = "no_instruction";
    public const string NoPayableNet = "no_payable_net";
    public const string NoRemainderAccount = "no_remainder_account";

    /// <summary>The note of a line that pays a refused one again.</summary>
    public const string PaidAgain = "reissued";

    public static SplitPlan Plan(decimal net, int decimals, IReadOnlyCollection<SplitAccount> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (net <= 0m)
        {
            return new SplitPlan([], NoPayableNet);
        }

        if (accounts.Count == 0)
        {
            return new SplitPlan([], NoInstruction);
        }

        var ordered = accounts.OrderBy(a => a.Priority).ThenBy(a => a.AccountId).ToList();
        if (ordered.Count(a => a.Kind == "remainder") != 1)
        {
            return new SplitPlan([], NoRemainderAccount);
        }

        var left = net;
        var lines = new List<SplitLine>();
        foreach (var account in ordered.Where(a => a.Kind != "remainder"))
        {
            var wanted = account.Kind == "percent"
                ? Math.Round(net * (account.Value ?? 0m) / 100m, decimals, MidpointRounding.AwayFromZero)
                : Math.Round(account.Value ?? 0m, decimals, MidpointRounding.AwayFromZero);
            var take = Math.Min(wanted, left);
            if (take > 0m)
            {
                lines.Add(new SplitLine(account.AccountId, take, take < wanted ? "capped" : account.Kind));
                left -= take;
            }
        }

        var remainder = ordered.First(a => a.Kind == "remainder");
        if (left > 0m)
        {
            lines.Add(new SplitLine(remainder.AccountId, left, "remainder"));
        }

        return new SplitPlan(lines, null);
    }
}

/// <summary>One finding of the validation of a batch before its file is downloaded. It carries a code and a line number, never a name, an account or an amount.</summary>
public sealed record PaymentFinding(string Code, int? LineNo, bool Blocking);

/// <summary>What the validation looks at on one line (the bank-file template says which of the account fields it needs).</summary>
public sealed record PaymentLineFacts(int LineNo, Guid ResultId, decimal Amount, string Mode, Guid? BankId, string? Iban, string? AccountNumber, string? Reference, Guid? AccountId, bool AccountEnded = false);

/// <summary>What the template needs of each line: the fields it uses (from the template's used placeholders).</summary>
/// <param name="Iban">The layout prints the IBAN of every line.</param>
/// <param name="AccountNumber">The layout prints the account number of every line.</param>
/// <param name="Bank">The layout prints the bank's code of every line.</param>
/// <param name="IbanIfAny">The layout prints the IBAN of a line that has one and nothing otherwise (G23, R-3630).</param>
/// <param name="AccountNumberIfAny">The same for the account number.</param>
public sealed record PaymentTemplateNeeds(bool Iban, bool AccountNumber, bool Bank, bool IbanIfAny = false, bool AccountNumberIfAny = false)
{
    public static PaymentTemplateNeeds None { get; } = new(false, false, false);
}

/// <summary>
/// The checks before a bank file is downloaded (slice S1.40a Build item 3; FR-HRM-PAY-23): zero or negative amounts, missing bank data for the fields the template uses, an IBAN
/// that fails the ISO check, the same account twice for one result, a reference used twice, and the batch total against its lines. A shared account between two employees is a
/// warning (HR answers it, FR-HRM-EMP-18). A layout that prints "the IBAN if there is one" or "the account number if there is one" is content with either (G23, R-3630), never with neither. No number of any bank is built in: what a template requires is what it uses, and a bank's own account format arrives with its template data (R-178).
/// </summary>
public static class PaymentChecks
{
    public const string NoLines = "no_lines";
    public const string AmountNotPositive = "amount_not_positive";
    public const string BankMissing = "bank_missing";
    public const string AccountMissing = "account_missing";
    public const string IbanMissing = "iban_missing";
    public const string IbanInvalid = "iban_invalid";
    public const string DuplicateLine = "duplicate_line";
    public const string DuplicateReference = "duplicate_reference";
    public const string SharedAccount = "shared_account";
    /// <summary>The account of the line was in force on the payment date and has ended since (R-3717): a warning, the late pay still goes there.</summary>
    public const string AccountEnded = "account_ended";
    public const string TotalMismatch = "total_mismatch";
    public const string RunTotalMismatch = "run_total_mismatch";
    public const string RunNotFinalized = "run_not_finalized";
    public const string TemplateMissing = "template_missing";
    public const string AccountMissingCompany = "company_account_missing";

    /// <summary>A name or a number of the line does not fit into the file's layout (review point R-3795).</summary>
    public const string TextUnfit = "text_unfit";

    /// <summary>The same for the company's own account.</summary>
    public const string CompanyTextUnfit = "company_text_unfit";

    /// <summary>Whether a printed value fits where the layout prints it: one line, none of the signs that divide the fields there, not wider than its column.</summary>
    public static bool Fits(string? value, string signs, int? width) =>
        string.IsNullOrEmpty(value) || (OneLineText.Holds(value) && value.AsSpan().IndexOfAny(signs) < 0 && (width is null || value.Length <= width));

    public static IReadOnlyList<PaymentFinding> Lines(IReadOnlyList<PaymentLineFacts> lines, PaymentTemplateNeeds needs, decimal batchTotal)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(needs);
        var found = new List<PaymentFinding>();
        if (lines.Count == 0)
        {
            found.Add(new PaymentFinding(NoLines, null, true));
            return found;
        }

        foreach (var line in lines)
        {
            if (line.Amount <= 0m)
            {
                found.Add(new PaymentFinding(AmountNotPositive, line.LineNo, true));
            }

            var bank = line.Mode is "bank_transfer" or "mobile_wallet";
            if (!bank)
            {
                continue;
            }

            if (needs.Bank && line.BankId is null)
            {
                found.Add(new PaymentFinding(BankMissing, line.LineNo, true));
            }

            var hasIban = !string.IsNullOrWhiteSpace(line.Iban);
            var hasNumber = !string.IsNullOrWhiteSpace(line.AccountNumber);
            if (needs.AccountNumber && !hasNumber)
            {
                found.Add(new PaymentFinding(AccountMissing, line.LineNo, true));
            }

            if (needs.Iban && !hasIban)
            {
                found.Add(new PaymentFinding(IbanMissing, line.LineNo, true));
            }
            else if ((needs.Iban || needs.IbanIfAny) && hasIban && Iban.Check(Iban.Normalize(line.Iban!)) is not null)
            {
                found.Add(new PaymentFinding(IbanInvalid, line.LineNo, true));
            }

            // A bank payment with no account at all, whatever the layout; or one whose layout would print none of what it has, so the file would not say where the money goes.
            var printed = (hasIban && (needs.Iban || needs.IbanIfAny)) || (hasNumber && (needs.AccountNumber || needs.AccountNumberIfAny));
            if (!needs.Iban && !needs.AccountNumber && (needs.IbanIfAny || needs.AccountNumberIfAny ? !printed : !hasIban && !hasNumber))
            {
                found.Add(new PaymentFinding(AccountMissing, line.LineNo, true));
            }
        }

        foreach (var group in lines.Where(l => l.AccountId is not null).GroupBy(l => (l.ResultId, l.AccountId)).Where(g => g.Count() > 1))
        {
            found.AddRange(group.Skip(1).Select(l => new PaymentFinding(DuplicateLine, l.LineNo, true)));
        }

        foreach (var group in lines.Where(l => !string.IsNullOrEmpty(l.Reference)).GroupBy(l => l.Reference, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            found.AddRange(group.Skip(1).Select(l => new PaymentFinding(DuplicateReference, l.LineNo, true)));
        }

        foreach (var group in lines.Where(l => !string.IsNullOrWhiteSpace(l.Iban) || !string.IsNullOrWhiteSpace(l.AccountNumber))
                     .GroupBy(l => $"{l.BankId}:{Iban.Normalize(l.Iban ?? string.Empty)}:{l.AccountNumber?.Trim()}", StringComparer.Ordinal).Where(g => g.Select(x => x.ResultId).Distinct().Count() > 1))
        {
            found.AddRange(group.Select(l => new PaymentFinding(SharedAccount, l.LineNo, false)));
        }

        found.AddRange(lines.Where(l => l.AccountEnded).Select(l => new PaymentFinding(AccountEnded, l.LineNo, false)));
        if (lines.Sum(l => l.Amount) != batchTotal)
        {
            found.Add(new PaymentFinding(TotalMismatch, null, true));
        }

        return found;
    }

    /// <summary>The totals of a run against its batches: every active line of the run adds up to the net of the results that are paid (FR-HRM-PAY-23: totals equal run totals).</summary>
    public static PaymentFinding? RunTotal(decimal runNet, decimal activeLines) => runNet == activeLines ? null : new PaymentFinding(RunTotalMismatch, null, true);
}

/// <summary>Where a payment goes, as the bank is told it.</summary>
public sealed record PaymentTarget(string? Mode, Guid? BankId, string? Iban, string? AccountNumber, string? Title);

/// <summary>Whether a refused payment would go to the same place again (G23, R-3633; FR-HRM-PAY-25).</summary>
public static class PaymentTargets
{
    /// <summary>The payment would go to another account now.</summary>
    public const string Corrected = "corrected";

    /// <summary>It would go to the account the bank refused.</summary>
    public const string Unchanged = "same";

    /// <summary>The person has no account in force that takes it.</summary>
    public const string None = "none";

    /// <summary>What the list of failed payments says of an account, for its texts.</summary>
    public static IReadOnlyList<string> States { get; } = [Corrected, Unchanged, None];

    /// <summary>The same way of paying, bank, IBAN, account number and account title. Spaces and capitals of an IBAN or a title do not count; a corrected title does, for a bank refuses a wrong name too.</summary>
    public static bool Same(PaymentTarget refused, PaymentTarget now)
    {
        ArgumentNullException.ThrowIfNull(refused);
        ArgumentNullException.ThrowIfNull(now);
        return refused.Mode == now.Mode && refused.BankId == now.BankId
            && Iban.Normalize(refused.Iban ?? string.Empty) == Iban.Normalize(now.Iban ?? string.Empty)
            && string.Equals(Squeezed(refused.AccountNumber), Squeezed(now.AccountNumber), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Squeezed(refused.Title), Squeezed(now.Title), StringComparison.OrdinalIgnoreCase);
    }

    private static string Squeezed(string? text) => string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Who may say that the bank made the payments of a batch, with or without a file of the bank (G23, R-3635, R-3636, review point R-3796; FR-HRM-PAY-25, FR-XM-32).</summary>
public static class PaymentConfirmations
{
    /// <summary>The caller may confirm.</summary>
    public const string Yes = "yes";

    /// <summary>The caller made the batch and nobody else could confirm it: they may, and it is recorded as done alone.</summary>
    public const string Alone = "alone";

    /// <summary>The caller made the batch and somebody else can confirm it: they may not.</summary>
    public const string SomebodyElse = "somebody_else";

    /// <summary>The answers a page can get, for its texts.</summary>
    public static IReadOnlyList<string> All { get; } = [Yes, Alone, SomebodyElse];

    /// <summary>The source of a kept entry that came from a file of the bank; an entry without a source says that the bank sent none.</summary>
    public const string Reply = "reply";

    public static string Decide(Guid maker, Guid caller, bool anybodyElse) => maker != caller ? Yes : anybodyElse ? SomebodyElse : Alone;

    /// <summary>The bank makes a payment after it was sent and not in the future: between the day of the download and today.</summary>
    public static bool DateFits(DateOnly valueDate, DateOnly downloadedOn, DateOnly today) => valueDate >= downloadedOn && valueDate <= today;
}

/// <summary>The reference of a payment line, the same in the file and in the bank's reply (unique, never reused).</summary>
public static class PaymentReferences
{
    public static string Of(string batchNo, int lineNo) => string.Create(CultureInfo.InvariantCulture, $"{batchNo}/{lineNo:0000}");

    /// <summary>The batch number: run number, a short mode code and a count that is never reused (cancelled batches keep theirs).</summary>
    public static string BatchNo(string runNo, string mode, int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{runNo}-{ModeCode(mode)}{count}");

    public static string ModeCode(string mode) => mode switch
    {
        "bank_transfer" => "B",
        "mobile_wallet" => "W",
        "cheque" => "Q",
        "cash" => "C",
        _ => "X",
    };
}

/// <summary>How one row of a bank's reply file is read: the columns that carry the reference, the result, the bank's own reference, the reason and the date (data, per bank: slice S1.40a Build item 4).</summary>
public sealed record ReplyMapping(
    string Delimiter,
    bool HasHeader,
    string ReferenceColumn,
    string StatusColumn,
    string[] PaidValues,
    string[] FailedValues,
    string? BankReferenceColumn,
    string? ReasonColumn,
    string? DateColumn,
    string? DateFormat)
{
    /// <summary>The neutral example layout: a comma separated file with a header row (reference, status, bank_reference, reason, date). It is an example, not a bank's format.</summary>
    public static ReplyMapping Example { get; } = new(",", true, "reference", "status", ["paid"], ["failed"], "bank_reference", "reason", "date", "yyyy-MM-dd");
}

/// <summary>One row of the reply: its position, the reference, the result and what the bank said.</summary>
public sealed record ReplyRow(int RowNo, string Reference, string? Status, string? BankReference, string? Reason, DateOnly? ValueDate, string? Problem);

/// <summary>Reads a reply file with a <see cref="ReplyMapping"/>. Rows that cannot be read are returned with their problem (never guessed).</summary>
public static class PaymentReplyReader
{
    public const string BadColumns = "errors.hrm.payment.reply_columns";
    public const string UnknownStatus = "unknown_status";
    public const string MissingReference = "missing_reference";
    public const string BadDate = "bad_date";

    public static (IReadOnlyList<ReplyRow> Rows, string? Error) Read(string text, ReplyMapping map)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(map);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => l.Length > 0).ToList();
        var rows = new List<ReplyRow>();
        if (lines.Count == 0)
        {
            return (rows, null);
        }

        var delimiter = map.Delimiter.Length == 0 ? ',' : map.Delimiter[0];
        Dictionary<string, int> index;
        var start = 0;
        if (map.HasHeader)
        {
            var header = Split(lines[0], delimiter);
            index = header.Select((h, i) => (Name: h.Trim(), i)).ToDictionary(x => x.Name, x => x.i, StringComparer.OrdinalIgnoreCase);
            start = 1;
            var needed = new[] { map.ReferenceColumn, map.StatusColumn };
            if (needed.Any(n => !index.ContainsKey(n)))
            {
                return (rows, BadColumns);
            }
        }
        else
        {
            index = Enumerable.Range(0, 64).ToDictionary(i => (i + 1).ToString(CultureInfo.InvariantCulture), i => i, StringComparer.Ordinal);
        }

        for (var n = start; n < lines.Count; n++)
        {
            var cells = Split(lines[n], delimiter);
            string? Cell(string? column) => column is not null && index.TryGetValue(column, out var i) && i < cells.Count ? cells[i].Trim() : null;
            var reference = Cell(map.ReferenceColumn) ?? string.Empty;
            var raw = Cell(map.StatusColumn);
            var status = raw is null ? null
                : map.PaidValues.Contains(raw, StringComparer.OrdinalIgnoreCase) ? "paid"
                : map.FailedValues.Contains(raw, StringComparer.OrdinalIgnoreCase) ? "failed" : null;
            DateOnly? date = null;
            string? problem = null;
            if (Cell(map.DateColumn) is { Length: > 0 } text1)
            {
                if (DateOnly.TryParseExact(text1, map.DateFormat ?? "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    date = d;
                }
                else
                {
                    problem = BadDate;
                }
            }

            if (reference.Length == 0)
            {
                problem = MissingReference;
            }
            else if (status is null)
            {
                problem = UnknownStatus;
            }

            rows.Add(new ReplyRow(n + 1, reference, status, Cell(map.BankReferenceColumn), Cell(map.ReasonColumn), date, problem));
        }

        return (rows, null);
    }

    private static List<string> Split(string line, char delimiter)
    {
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    quoted = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == delimiter)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString());
        return cells;
    }
}
