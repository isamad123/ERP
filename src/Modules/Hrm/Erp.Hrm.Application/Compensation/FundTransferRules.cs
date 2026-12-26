namespace Erp.Hrm.Application.Compensation;

/// <summary>Where the provident fund account of somebody who moved to another company stands (slice S1.83f, FR-XM-30, R-2560 to R-2563).</summary>
public static class FundTransferStates
{
    /// <summary>Nothing stands in the way: the next daily run moves it.</summary>
    public const string Due = "due";

    /// <summary>A payroll of the first company that holds the person is not paid yet: until then a payslip, and the contribution in it, can still be taken back.</summary>
    public const string WaitingPayroll = "waiting_payroll";

    /// <summary>A salary of the person there is held, or released and not yet paid, or was reversed and is not paid again: its contribution can still be taken back or come once more (R-2651).</summary>
    public const string WaitingSalary = "waiting_salary";

    /// <summary>The month the entries would stand in is closed in one of the companies, and the next open one has not begun (R-2655).</summary>
    public const string WaitingPeriod = "waiting_period";

    /// <summary>A withdrawal, payout, adjustment or profit allocation waits for a second person.</summary>
    public const string WaitingRequest = "waiting_request";

    /// <summary>The move did not carry the service over; whether the fund goes along then is not specified.</summary>
    public const string ServiceRestarted = "service_restarted";

    /// <summary>The new company has no fund scheme with this code, and HR has opened no account with it for the person there.</summary>
    public const string NoScheme = "no_scheme";

    /// <summary>The person has no pay group in the new company yet, so nobody knows the currency there (R-2652).</summary>
    public const string NoPayGroup = "no_pay_group";

    /// <summary>The new company's fund is kept in another currency; nothing is ever converted.</summary>
    public const string OtherCurrency = "other_currency";

    /// <summary>The person's account in the new company is closed.</summary>
    public const string AccountClosed = "account_closed";

    /// <summary>The states a person has to act on; the others end by themselves.</summary>
    public static IReadOnlyList<string> NeedPerson { get; } = [ServiceRestarted, NoScheme, NoPayGroup, OtherCurrency, AccountClosed];
}

/// <summary>
/// What the decision about one account needs. <paramref name="Empty"/>: nothing is left in it. <paramref name="SalarySettled"/>: no salary there is held, unpaid or reversed without a new one.
/// <paramref name="CurrencyThere"/>: null while it is not known. <paramref name="TargetAccountStatus"/>: of the person's account with the same scheme code in the new company, null when there is none.
/// <paramref name="MonthOpen"/>: the day of the entries is known and has come.
/// </summary>
public sealed record FundTransferFacts(bool Empty, bool ServiceKept, bool PayrollPaid, bool SalarySettled, bool RequestWaiting, string CurrencyCode, bool SchemeThere, string? CurrencyThere, string? TargetAccountStatus, bool MonthOpen);

/// <summary>A pay period of one of the two companies, as the date rule needs it.</summary>
public sealed record FundMonth(DateOnly Start, DateOnly End, bool Closed);

/// <summary>The rules of a fund account on a move to another company (S1.83f). Pure; the date rule keeps every balance of a day at zero or above.</summary>
public static class FundTransferRules
{
    /// <summary>First what a person has to decide, so it is seen from the first day on, then what ends by itself. An empty account has nothing to decide: it only closes (R-2654).</summary>
    public static string Decide(FundTransferFacts f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var decide = f.Empty ? null
            : !f.ServiceKept ? FundTransferStates.ServiceRestarted
            : f.TargetAccountStatus == "closed" ? FundTransferStates.AccountClosed
            : f.TargetAccountStatus is null && !f.SchemeThere ? FundTransferStates.NoScheme
            : f.CurrencyThere is null ? FundTransferStates.NoPayGroup
            : f.CurrencyThere != f.CurrencyCode ? FundTransferStates.OtherCurrency
            : null;
        return decide ?? (f.RequestWaiting ? FundTransferStates.WaitingRequest
            : !f.PayrollPaid ? FundTransferStates.WaitingPayroll
            : !f.SalarySettled ? FundTransferStates.WaitingSalary
            : !f.MonthOpen ? FundTransferStates.WaitingPeriod
            : FundTransferStates.Due);
    }

    /// <summary>
    /// The day both entries carry: the first day in the new company, or the last entry of the old account or the opening of the new one when that is later. A closed month of either company takes nothing
    /// (R-2551, R-2655): then the first day that is open in both. Null when a calendar has no open month after it.
    /// </summary>
    public static DateOnly? DateOf(DateOnly firstDay, DateOnly? lastEntry, DateOnly? openedThere, params IReadOnlyList<FundMonth>[] calendars)
    {
        ArgumentNullException.ThrowIfNull(calendars);
        var day = new[] { firstDay, lastEntry ?? firstDay, openedThere ?? firstDay }.Max();
        while (calendars.FirstOrDefault(c => c.Any(m => m.Closed && m.Start <= day && m.End >= day)) is { } closed)
        {
            var open = closed.Where(m => !m.Closed && m.Start > day).OrderBy(m => m.Start).FirstOrDefault();
            if (open is null)
            {
                return null;
            }

            day = open.Start;
        }

        return day;
    }
}
