namespace Erp.Hrm.Application.Compensation;

/// <summary>One entry of a provident fund account as the pure rules need it (slice S1.44b Build item 5; FR-HRM-CMP-04): the date, the kind and the signed amount.</summary>
public sealed record FundEntryView(Guid Id, DateOnly EntryDate, string Kind, decimal Amount, string? Reference);

/// <summary>An open account with its balance on a date, the input of a profit allocation.</summary>
public sealed record FundBalanceView(Guid AccountId, Guid EmploymentId, decimal Balance);

/// <summary>What a profit allocation gives one account: the amount that is added to its balance.</summary>
public sealed record FundProfitShare(Guid AccountId, Guid EmploymentId, decimal Balance, decimal Amount);

/// <summary>The total of the entries of one kind inside a statement's range.</summary>
public sealed record FundKindTotal(string Kind, decimal Amount);

/// <summary>A statement of an account for a date range: the balance before it, the entries in it, their totals by kind and the closing balance (always opening plus entries).</summary>
public sealed record FundStatement(DateOnly From, DateOnly To, decimal Opening, IReadOnlyList<FundEntryView> Entries, IReadOnlyList<FundKindTotal> Totals, decimal Closing);

/// <summary>
/// The pure rules of the provident fund (slice S1.44b Build item 5; FR-HRM-CMP-04, FR-XM-05, FR-XM-06, AS-4): a statement of a range, the profit allocation by a rate the customer
/// entered, and the checks of a withdrawal. Money is decimal, rounded to the four places of the ledger (away from zero: a customer's fund rule for another rounding is a later setting, R-466);
/// no rate, limit or share is built in: every number is an input.
/// </summary>
public static class FundRules
{
    public const string KindEmployee = "employee_contribution";
    public const string KindEmployer = "employer_contribution";
    public const string KindProfit = "profit";
    public const string KindWithdrawal = "withdrawal";
    public const string KindAdjustment = "adjustment";
    public const string KindTransferOut = "transfer_out";
    public const string KindTransferIn = "transfer_in";

    public const string RateInvalid = "errors.hrm.fund.rate_invalid";
    public const string AmountInvalid = "errors.hrm.fund.amount_invalid";
    public const string ExceedsBalance = "errors.hrm.fund.exceeds_balance";
    public const string NotActive = "errors.hrm.fund.account_not_active";

    /// <summary>The kinds an account can hold, in the order a statement lists them.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [KindEmployee, KindEmployer, KindProfit, "loan", "loan_repayment", KindWithdrawal, "payout", KindAdjustment, KindTransferOut, KindTransferIn];

    /// <summary>The sign a kind's amount must have: 1 adds, -1 takes away, 0 either (an adjustment).</summary>
    public static int SignOf(string kind) => kind switch
    {
        KindEmployee or KindEmployer or KindProfit or KindTransferIn or "loan_repayment" => 1,
        KindWithdrawal or "payout" or KindTransferOut or "loan" => -1,
        _ => 0,
    };

    /// <summary>The balance of the entries up to and including a date.</summary>
    public static decimal BalanceOn(IEnumerable<FundEntryView> entries, DateOnly date) => entries.Where(e => e.EntryDate <= date).Sum(e => e.Amount);

    /// <summary>The statement of a range: opening is the sum before the first day, the closing balance is opening plus what the range holds.</summary>
    public static FundStatement Statement(IReadOnlyCollection<FundEntryView> entries, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var opening = entries.Where(e => e.EntryDate < from).Sum(e => e.Amount);
        var inRange = entries.Where(e => e.EntryDate >= from && e.EntryDate <= to).OrderBy(e => e.EntryDate).ThenBy(e => e.Id).ToList();
        var totals = inRange.GroupBy(e => e.Kind).OrderBy(g => Order(g.Key)).Select(g => new FundKindTotal(g.Key, g.Sum(e => e.Amount))).ToList();
        return new FundStatement(from, to, opening, inRange, totals, opening + inRange.Sum(e => e.Amount));
    }

    /// <summary>
    /// The profit allocation of a rate (a percentage of the balance on the allocation date, above zero and not above 100; the customer's own number): every account with a balance gets the rounded share;
    /// an account whose share rounds to nothing gets none. The plan is a pure function of the balances, so the same inputs always give the same amounts.
    /// </summary>
    public static (IReadOnlyList<FundProfitShare> Shares, string? Problem) Allocate(decimal ratePercent, IEnumerable<FundBalanceView> balances)
    {
        ArgumentNullException.ThrowIfNull(balances);
        if (ratePercent <= 0m || ratePercent > 100m)
        {
            return ([], RateInvalid);
        }

        var shares = balances.Where(b => b.Balance > 0m)
            .Select(b => new FundProfitShare(b.AccountId, b.EmploymentId, b.Balance, Math.Round(b.Balance * ratePercent / 100m, 4, MidpointRounding.AwayFromZero)))
            .Where(s => s.Amount > 0m).OrderBy(s => s.AccountId).ToList();
        return (shares, null);
    }

    /// <summary>A withdrawal or payout is an amount above zero that the balance on the date covers.</summary>
    public static string? CheckWithdrawal(decimal amount, decimal balance, bool accountActive)
    {
        if (!accountActive)
        {
            return NotActive;
        }

        if (amount <= 0m || decimal.Round(amount, 4) != amount)
        {
            return AmountInvalid;
        }

        return amount > balance ? ExceedsBalance : null;
    }

    private static int Order(string kind)
    {
        var i = Kinds.ToList().IndexOf(kind);
        return i < 0 ? int.MaxValue : i;
    }
}

/// <summary>What the accrual job does for one employee, period and kind: nothing, a first row, or a reversal of the live row and a new one.</summary>
public enum LiabilityStep
{
    Skip,
    Add,
    Correct,
}

/// <summary>The pure rules of the liability accrual (slice S1.44b Build item 6; FR-HRM-CMP-07, FR-XM-05, Q3).</summary>
public static class LiabilityRules
{
    public const string KindGratuity = "gratuity";
    public const string KindLeaveEncashment = "leave_encashment";
    public const string StatusCalculated = "calculated";
    public const string StatusRuleMissing = "rule_missing";
    public const string StatusNotEntitled = "not_entitled";

    /// <summary>
    /// The step for a liability worked out for a period. <paramref name="liveMovement"/> is the movement of the period's live row (null: none yet) and <paramref name="chainBalance"/> the balance of the
    /// employee's rows of this kind. A movement is the liability less the balance before the period's row, so a period's row always leaves the balance at the liability. Only the newest period of a chain
    /// can be accrued or corrected: an older one is skipped (its figure is a record, FR-XM-05).
    /// </summary>
    public static (LiabilityStep Step, decimal Movement) Plan(decimal liability, decimal chainBalance, decimal? liveMovement, bool periodIsNewest)
    {
        if (liveMovement is null)
        {
            if (!periodIsNewest)
            {
                return (LiabilityStep.Skip, 0m); // a later period was accrued first: this one is not measured against its balance (review M2)
            }

            var movement = liability - chainBalance;
            return movement == 0m && chainBalance == 0m && liability == 0m ? (LiabilityStep.Skip, 0m) : (LiabilityStep.Add, movement);
        }

        if (!periodIsNewest)
        {
            return (LiabilityStep.Skip, 0m);
        }

        var before = chainBalance - liveMovement.Value; // the balance without the live row
        return before + liveMovement.Value == liability ? (LiabilityStep.Skip, 0m) : (LiabilityStep.Correct, liability - before);
    }
}
