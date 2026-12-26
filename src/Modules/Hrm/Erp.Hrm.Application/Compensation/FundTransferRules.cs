namespace Erp.Hrm.Application.Compensation;

/// <summary>Where the provident fund account of somebody who moved to another company stands (slice S1.83f, FR-XM-30, R-2560 to R-2563).</summary>
public static class FundTransferStates
{
    /// <summary>Nothing stands in the way: the next daily run moves it.</summary>
    public const string Due = "due";

    /// <summary>A payroll of the first company that holds the person is not paid yet: until then a payslip, and the contribution in it, can still be taken back.</summary>
    public const string WaitingPayroll = "waiting_payroll";

    /// <summary>A withdrawal, payout, adjustment or profit allocation waits for a second person.</summary>
    public const string WaitingRequest = "waiting_request";

    /// <summary>The move did not carry the service over; whether the fund goes along then is not specified.</summary>
    public const string ServiceRestarted = "service_restarted";

    /// <summary>The new company has no fund scheme with this code, and HR has opened no account with it for the person there.</summary>
    public const string NoScheme = "no_scheme";

    /// <summary>The new company's fund is kept in another currency; nothing is ever converted.</summary>
    public const string OtherCurrency = "other_currency";

    /// <summary>The person's account in the new company is closed.</summary>
    public const string AccountClosed = "account_closed";

    /// <summary>The states a person has to act on; the others end by themselves.</summary>
    public static IReadOnlyList<string> NeedPerson { get; } = [ServiceRestarted, NoScheme, OtherCurrency, AccountClosed];
}

/// <summary>What the decision about one account needs. <paramref name="TargetAccountStatus"/>: of the person's account with the same scheme code in the new company, null when there is none.</summary>
public sealed record FundTransferFacts(bool ServiceKept, bool PayrollPaid, bool RequestWaiting, string CurrencyCode, bool SchemeThere, string? CurrencyThere, string? TargetAccountStatus);

/// <summary>The rules of a fund account on a move to another company (S1.83f). Pure; the date rule keeps every balance of a day at zero or above.</summary>
public static class FundTransferRules
{
    /// <summary>First what a person has to decide, so it is seen from the first day on, then what ends by itself.</summary>
    public static string Decide(FundTransferFacts f)
    {
        ArgumentNullException.ThrowIfNull(f);
        return !f.ServiceKept ? FundTransferStates.ServiceRestarted
            : f.TargetAccountStatus == "closed" ? FundTransferStates.AccountClosed
            : f.TargetAccountStatus is null && !f.SchemeThere ? FundTransferStates.NoScheme
            : f.CurrencyThere is not null && f.CurrencyThere != f.CurrencyCode ? FundTransferStates.OtherCurrency
            : f.RequestWaiting ? FundTransferStates.WaitingRequest
            : !f.PayrollPaid ? FundTransferStates.WaitingPayroll
            : FundTransferStates.Due;
    }

    /// <summary>The day both entries carry: the first day in the new company, or the last entry of the old account or the opening of the new one when that is later.</summary>
    public static DateOnly DateOf(DateOnly firstDay, DateOnly? lastEntry, DateOnly? openedThere) => new[] { firstDay, lastEntry ?? firstDay, openedThere ?? firstDay }.Max();
}
