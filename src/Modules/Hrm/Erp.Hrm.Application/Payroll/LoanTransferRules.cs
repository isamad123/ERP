using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>What stands in the way of a loan on a transfer between companies, or what happened to it (slice S1.75b, R-2067, R-2068; FR-XM-30).</summary>
public static class LoanTransferStates
{
    /// <summary>The rest of the loan is in the second company.</summary>
    public const string Moved = "moved";

    /// <summary>Nothing stands in the way: it moves now.</summary>
    public const string Due = "due";

    /// <summary>The first company's payroll of the period that holds the last day has not recovered yet, or a run that is not final yet holds an installment (R-2180).</summary>
    public const string WaitingPayroll = "waiting_payroll";

    /// <summary>A request to change the loan, or a repayment, waits for a decision.</summary>
    public const string WaitingRequest = "waiting_request";

    /// <summary>The second company has no active loan type of the same code and kind: HR chooses one.</summary>
    public const string NeedsType = "needs_type";

    public const string NoPayGroup = "no_pay_group";
    public const string CurrencyDiffers = "currency_differs";
    public const string FrequencyDiffers = "frequency_differs";
    public const string CalendarShort = "calendar_short";

    /// <summary>The open installments do not add up to the ledger's balance: a person looks at it, nothing is worked out again.</summary>
    public const string ScheduleDiffers = "schedule_differs";

    /// <summary>Applied for or approved, but not paid out: it does not move.</summary>
    public const string NotPaidOut = "not_paid_out";

    /// <summary>The transfer says <c>settle</c>: the balance stays with the first company and is repaid outside payroll (R-2187).</summary>
    public const string Left = "left";

    /// <summary>The move itself failed (for example no number series in the second company); the daily pass tries it again (R-2181).</summary>
    public const string Failed = "failed";

    public static IReadOnlyList<string> All { get; } =
        [Moved, Due, WaitingPayroll, WaitingRequest, NeedsType, NoPayGroup, CurrencyDiffers, FrequencyDiffers, CalendarShort, ScheduleDiffers, NotPaidOut, Left, Failed];
}

/// <summary>The facts of one loan on a transfer, as the decision reads them.</summary>
public sealed record LoanTransferFacts(
    string LoanStatus, bool Settle, bool PayrollDone, bool RequestOpen, decimal Balance, decimal OpenPrincipal, int OpenInstallments, string Currency, string? FromFrequency, bool TypeFound,
    string? ToCurrency, string? ToFrequency, int FreePeriods);

/// <summary>Pure: whether a loan moves with a person to another company of the group, and if not, the one reason a person has to look at first.</summary>
public static class LoanTransferRules
{
    public const string NoTransfer = "errors.hrm.loan.transfer.none";
    public const string NotMappable = "errors.hrm.loan.transfer.not_mappable";
    public const string TypeInvalid = "errors.hrm.loan.transfer.type";
    public const string OwnLoan = "errors.hrm.loan.transfer.own";

    public static IReadOnlyList<string> Keys { get; } = [NoTransfer, NotMappable, TypeInvalid, OwnLoan];

    /// <summary>
    /// Whether a person has to do something before the loan can move or be closed (R-2181): payroll is told once when a loan comes to such a state. Waiting for a payroll run or
    /// for a decision that is already asked for ends by itself.
    /// </summary>
    public static bool NeedsPerson(string state) =>
        state is not (LoanTransferStates.Moved or LoanTransferStates.Due or LoanTransferStates.WaitingPayroll or LoanTransferStates.WaitingRequest);

    public static string Decide(LoanTransferFacts f)
    {
        ArgumentNullException.ThrowIfNull(f);
        return f switch
        {
            { LoanStatus: "transferred" } => LoanTransferStates.Moved,
            { LoanStatus: not "active" } => LoanTransferStates.NotPaidOut,
            { Settle: true } => LoanTransferStates.Left,
            { PayrollDone: false } => LoanTransferStates.WaitingPayroll,
            { RequestOpen: true } => LoanTransferStates.WaitingRequest,
            _ when f.Balance <= 0m || f.OpenInstallments == 0 || f.OpenPrincipal != f.Balance => LoanTransferStates.ScheduleDiffers,
            { ToCurrency: null } => LoanTransferStates.NoPayGroup,
            _ when f.ToCurrency != f.Currency => LoanTransferStates.CurrencyDiffers,
            _ when f.ToFrequency != f.FromFrequency => LoanTransferStates.FrequencyDiffers,
            { TypeFound: false } => LoanTransferStates.NeedsType,
            _ when f.FreePeriods < f.OpenInstallments => LoanTransferStates.CalendarShort,
            _ => LoanTransferStates.Due,
        };
    }
}

/// <summary>HR's choice of the loan type of the second company for a loan that has none of the same code and kind.</summary>
public sealed record LoanTransferMap(Guid? LoanId, Guid? ToLoanTypeId);

/// <summary>Move what is due now; with <c>Maps</c> also the loans that only needed a type.</summary>
public sealed record LoanTransferInput(IReadOnlyList<LoanTransferMap>? Maps);

/// <summary>The loans of a person who moved to another company of the group (slice S1.75b, FR-XM-30): what moved, what waits and why, and HR's push or choice of a type.</summary>
public interface ILoanTransferService
{
    Task<PeopleResult> GetAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> MoveAsync(Guid employmentId, LoanTransferInput input, CancellationToken cancellationToken);
}
