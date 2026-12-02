using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compensation;

/// <summary>Open a provident fund account for an employment and a scheme (slice S1.44b Build item 5). The scheme code is the policy code of the S1.37 contribution scheme.</summary>
public sealed class FundAccountRequest
{
    public Guid? EmploymentId { get; init; }

    public string? SchemeCode { get; init; }

    public DateOnly? OpenedOn { get; init; }
}

/// <summary>Close an account on a date; only an account with nothing left in it can be closed (pay it out first).</summary>
public sealed class FundCloseRequest
{
    public DateOnly? ClosedOn { get; init; }
}

/// <summary>
/// Ask for a fund entry that needs a second person: a <c>withdrawal</c> or a <c>payout</c> (the amount is above zero and is taken from the balance) or an <c>adjustment</c> (a signed amount; the way to put a
/// mistake right, FR-XM-05). The reason is required for an adjustment.
/// </summary>
public sealed class FundEntryRequest
{
    public string? Kind { get; init; }

    public decimal? Amount { get; init; }

    public DateOnly? Date { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// A profit allocation: the customer's own rate (a percentage of each balance on the date, never defaulted) for a scheme of a company (Q2). <c>Preview</c> shows the shares and writes nothing;
/// otherwise the allocation is held for a second person.
/// </summary>
public sealed class FundAllocationRequest
{
    public Guid? CompanyId { get; init; }

    public string? SchemeCode { get; init; }

    public decimal? RatePercent { get; init; }

    public DateOnly? Date { get; init; }

    public string? Reason { get; init; }

    public bool? Preview { get; init; }
}

/// <summary>The provident fund (slice S1.44b Build item 5; FR-HRM-CMP-04, GHR-06, FR-XM-32).</summary>
public interface IFundService
{
    Task<PeopleResult> AccountsAsync(Guid companyId, Guid? employmentId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> OpenAsync(FundAccountRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> CloseAsync(Guid accountId, FundCloseRequest request, CancellationToken cancellationToken);

    /// <summary>The statement of an account for a range (default: the company's year to date): opening, entries, totals by kind, closing; salary class, access-logged.</summary>
    Task<PeopleResult> StatementAsync(Guid accountId, DateOnly? from, DateOnly? until, CancellationToken cancellationToken);

    /// <summary>The statement as a document (PDF of the <c>pf_statement</c> template of the company, in the language asked).</summary>
    Task<PeopleResult> StatementFileAsync(Guid accountId, DateOnly? from, DateOnly? until, string? language, CancellationToken cancellationToken);

    Task<PeopleResult> RequestEntryAsync(Guid accountId, FundEntryRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> AllocateAsync(FundAllocationRequest request, CancellationToken cancellationToken);

    /// <summary>The caller's own accounts with their balances and entries.</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);
}

/// <summary>Run or preview the liability accrual of a pay period (slice S1.44b Build item 6). Without a kind every kind is run.</summary>
public sealed class LiabilityRunRequest
{
    public Guid? PayPeriodId { get; init; }

    public string? Kind { get; init; }

    public bool? Preview { get; init; }
}

/// <summary>The liability accruals (slice S1.44b Build item 6; FR-HRM-CMP-07, GHR-06, FR-XM-27, D-43: rows and an event, never a ledger of Finance).</summary>
public interface ILiabilityService
{
    /// <summary>Works out every employee's liability of the period's last day from the registered calculators and writes what changed (a first row, or a reversal and a new row); a preview writes nothing.</summary>
    Task<PeopleResult> RunAsync(LiabilityRunRequest request, CancellationToken cancellationToken);

    /// <summary>The accrual rows of a company (and period, kind, employment), the live ones first, with their reversals.</summary>
    Task<PeopleResult> ListAsync(Guid companyId, Guid? payPeriodId, string? kind, Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>Per period and kind: the balance, the movement and the people whose liability could not be worked out (rule not configured).</summary>
    Task<PeopleResult> SummaryAsync(Guid companyId, Guid? payPeriodId, CancellationToken cancellationToken);

    /// <summary>The accrual of the periods that have a locked regular run and no accrual yet (the job's work); returns how many periods were accrued.</summary>
    Task<int> AccrueDuePeriodsAsync(CancellationToken cancellationToken);
}

/// <summary>A document made on demand: the file and its name.</summary>
public sealed record RewardsFile(byte[] Content, string FileName);

/// <summary>The total rewards statement of an employee for a year (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06).</summary>
public interface IRewardsService
{
    /// <summary>The year's figures: pay from the locked runs, benefits, employer contributions, the provident fund and the liability balances; salary class, access-logged.</summary>
    Task<PeopleResult> StatementAsync(Guid employmentId, int year, CancellationToken cancellationToken);

    /// <summary>The statement as a PDF of the <c>total_rewards</c> template (English or Urdu).</summary>
    Task<PeopleResult> StatementFileAsync(Guid employmentId, int year, string? language, CancellationToken cancellationToken);

    /// <summary>The caller's own employments.</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);
}
