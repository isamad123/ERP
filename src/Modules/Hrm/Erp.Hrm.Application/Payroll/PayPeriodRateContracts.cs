using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The rate a person asks for (slice S1.75b, R-2064): <c>FromCurrency</c> and either a reference rate they picked (<c>ReferenceRateId</c>, whose value and date are read by the
/// server) or a typed <c>Rate</c> with its <c>RateDate</c> and its <c>Source</c> in words. <c>Reason</c> is shown to the approver.
/// </summary>
public sealed record PayPeriodRateRequest(string? FromCurrency, Guid? ReferenceRateId, decimal? Rate, DateOnly? RateDate, string? Source, string? Reason);

/// <summary>
/// The exchange rate of a pay period for pay agreed in another currency (slice S1.75b, FR-HRM-PAY-37; R-2055, R-2064): the period's rates with their history and the currencies its
/// employees need, the kernel's reference rates a person may pick from (never picked or suggested by the system), and the request, which always waits for a second person.
/// </summary>
public interface IPayPeriodRateService
{
    Task<PeopleResult> ListAsync(Guid payPeriodId, CancellationToken cancellationToken);

    Task<PeopleResult> ReferencesAsync(Guid payPeriodId, string? currency, CancellationToken cancellationToken);

    Task<PeopleResult> RequestAsync(Guid payPeriodId, PayPeriodRateRequest request, CancellationToken cancellationToken);
}

/// <summary>The keys and limits of a pay period's rate (pure; kept in step with the localization files by a unit test).</summary>
public static class PayPeriodRateRules
{
    public const string ChangeKind = "hrm.pay_period_rate.change";
    public const string Reference = "reference";
    public const string Manual = "manual";
    public const int SourceLength = 300;

    private const string P = "errors.hrm.pay.fx.";
    public const string CurrencyNotNeeded = P + "currency_not_needed";
    public const string CurrencyUnknown = P + "currency_unknown";
    public const string RateInvalid = P + "rate_invalid";
    public const string ReferenceInvalid = P + "reference_invalid";
    public const string ReferenceOrManual = P + "reference_or_manual";
    public const string PeriodClosed = P + "period_closed";
    public const string Fixed = P + "fixed";
    public const string Changed = P + "changed";
    public const string Pending = P + "pending";

    /// <summary>The approver's own salary is paid at this rate (review M5, R-2184): another person decides. Asking for it is allowed, because somebody else approves.</summary>
    public const string OwnPay = P + "own_pay";

    /// <summary>A wage is read from a salary agreed in another currency than the pay group pays in (gratuity, leave value; review M4, R-2183): it is unknown there, never converted.</summary>
    public const string WageOtherCurrency = P + "wage_other_currency";

    public static IReadOnlyList<string> Keys { get; } = [CurrencyNotNeeded, CurrencyUnknown, RateInvalid, ReferenceInvalid, ReferenceOrManual, PeriodClosed, Fixed, Changed, Pending, OwnPay, WageOtherCurrency];

    /// <summary>Whether a typed rate fits the column exactly: above zero, at most ten decimal places and nine digits before them.</summary>
    public static bool RateFits(decimal rate) => rate > 0m && decimal.Round(rate, 10) == rate && rate < 1_000_000_000m;
}
