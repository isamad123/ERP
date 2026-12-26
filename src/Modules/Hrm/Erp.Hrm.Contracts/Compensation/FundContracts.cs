namespace Erp.Hrm.Contracts.Compensation;

/// <summary>
/// Permissions of the provident fund, the liability accruals and the total rewards statements (slice S1.44b, CR-100 S1.44b detail; FR-HRM-CMP-04, CMP-06, CMP-07, GHR-06, FR-XM-32).
/// The generated reads of the three tables stay (rows by the data scope, amounts by the salary class); the generated writes are closed and these hand-written codes replace them. Every amount is salary-class data.
/// </summary>
public static class FundPermissions
{
    /// <summary>Read accounts (the generated read's code; an employee reads their own through the scope).</summary>
    public const string AccountsRead = "hrm.provident_fund_accounts.read";

    /// <summary>Open an account for an employment and a scheme (the code the generated create had).</summary>
    public const string AccountsCreate = "hrm.provident_fund_accounts.create";

    /// <summary>Close an account (the code the generated update had).</summary>
    public const string AccountsUpdate = "hrm.provident_fund_accounts.update";

    /// <summary>Read the ledger (the generated read's code).</summary>
    public const string LedgerRead = "hrm.provident_fund_ledger.read";

    /// <summary>Ask for a withdrawal, payout or adjustment entry (held for a second person; the code the generated create had).</summary>
    public const string LedgerCreate = "hrm.provident_fund_ledger.create";

    /// <summary>Ask for a profit allocation by a rate and a date the customer enters (held for a second person).</summary>
    public const string LedgerAllocate = "hrm.provident_fund_ledger.allocate";

    /// <summary>Approve a held fund entry (never the person who asked, and never one's own account: FR-XM-32).</summary>
    public const string LedgerApprove = "hrm.provident_fund_ledger.approve";

    /// <summary>Read the liability accruals (the generated read's code).</summary>
    public const string AccrualsRead = "hrm.liability_accruals.read";

    /// <summary>Run or preview the liability accrual of a pay period (the code the generated create had).</summary>
    public const string AccrualsCreate = "hrm.liability_accruals.create";

    /// <summary>Read a total rewards statement (an employee reads their own).</summary>
    public const string RewardsRead = "hrm.comp.rewards.read";

    public static IReadOnlyList<string> HandWritten { get; } = [AccountsCreate, AccountsUpdate, LedgerCreate, LedgerAllocate, LedgerApprove, AccrualsCreate, RewardsRead];
}

/// <summary>Events, jobs and kinds of the fund and the liabilities (slice S1.44b; CR-100 S1.44b detail, Q7).</summary>
public static class FundEvents
{
    /// <summary>Raised per pay period and company after the accrual job wrote its rows: the liability movements by kind for Finance (S1.45 turns it into an accounting event).</summary>
    public const string LiabilityAccrued = "hrm.liability.accrued";

    public const string LiabilityAggregate = "hrm.liability_period";

    public const string AccrualJob = "hrm.liability_accrue";

    /// <summary>The held-change kind of a fund entry the customer asks for.</summary>
    public const string EntryKind = "hrm.pf.entry";

    public const string AccountAggregate = "hrm.provident_fund_account";

    /// <summary>S1.83f (FR-XM-30): one per company when an account moved with a person to another company; the journal's fact of that company. No person is named.</summary>
    public const string Transferred = "hrm.provident_fund.transferred";

    /// <summary>S1.83f: an account of somebody who moved stays behind and a person has to decide; raised once for each reason.</summary>
    public const string TransferWaiting = "hrm.provident_fund.transfer_waiting";

    public const string PostedSource = "hrm.pay_run";

    public const string WithdrawalSource = "hrm.pf_request";

    public const string ProfitSource = "hrm.pf_profit";
}

/// <summary>What posting a locked run did to the fund ledger: entries written (employee and employer shares), accounts opened on the way and shares nobody could take (no account).</summary>
public sealed record FundPostingResult(int Entries, int Opened, int Unplaced);

/// <summary>
/// The provident fund's write when a pay run locks (slice S1.44b Build item 5; FR-HRM-CMP-04): the run's <c>provident_fund</c> shares (<c>IContributionLines</c>, read from the frozen snapshot) become
/// ledger entries, once per run and share (the database's unique key makes a second posting impossible); a reopened run takes its entries back with reversing entries. S1.38's lock and reopen call it in their
/// own transaction.
/// </summary>
public interface IProvidentFundPosting
{
    Task<FundPostingResult> PostRunAsync(Guid payRunId, CancellationToken cancellationToken);

    /// <summary>The reversing entries of a run that is reopened (a correction is a later entry, FR-XM-05); a run that posted nothing writes nothing.</summary>
    Task<int> ReverseRunAsync(Guid payRunId, CancellationToken cancellationToken);
}

/// <summary>The balance of an employee's fund accounts on a date, for the final settlement (S1.43) and the clearance: applies no permission or scope (the caller checks).</summary>
public sealed record FundBalance(Guid EmploymentId, Guid AccountId, string SchemeCode, string CurrencyCode, decimal Balance, string Status);

public interface IProvidentFundBalances
{
    Task<IReadOnlyList<FundBalance>> ForAsync(IReadOnlyCollection<Guid> employmentIds, DateOnly asOf, CancellationToken cancellationToken);
}

/// <summary>
/// What a liability calculator found (slice S1.44b Build item 6, Q3): <c>calculated</c> or <c>not_entitled</c> with an amount, <c>rule_missing</c> or <c>incomplete</c> without one (listed, never zero).
/// </summary>
public sealed record LiabilityFigure(string Status, decimal? Amount, string? CurrencyCode, string? ReasonKey, string? Basis)
{
    public bool IsFigure => Status is "calculated" or "not_entitled";
}

/// <summary>
/// A liability calculator: one per liability kind, registered by a module or a pack (no formula lives in the accrual job). The gratuity calculator is the S1.37 one; a kind with no calculator is
/// reported as "rule not configured" (Q3). Applies no permission or scope: the job and the endpoints check them.
/// </summary>
public interface ILiabilityCalculator
{
    /// <summary>The liability kind it answers for: <c>gratuity</c>, <c>leave_encashment</c> or <c>other</c>.</summary>
    string Kind { get; }

    Task<LiabilityFigure> CalculateAsync(Guid employmentId, DateOnly asOf, CancellationToken cancellationToken);
}
