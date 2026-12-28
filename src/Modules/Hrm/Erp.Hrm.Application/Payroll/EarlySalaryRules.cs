using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The early salary part of <c>POST /api/hrm/pay-runs</c> with kind <c>early_salary</c> (slice S1.82a, CR-201): the release date, exactly one of a share of the projected net in percent (up to 100)
/// and a fixed cap, the reason, the component that carries the payment and the deduction that carries "already paid" at month end (R-2101), and who is paid: the request's named employees, or an
/// S1.23 rule, or units with their sub-units. Nothing has a default.
/// </summary>
public sealed record EarlySalaryInput(
    DateOnly? ReleaseDate, decimal? SharePercent, decimal? CapAmount, string? Reason, Guid? PaymentComponentId, Guid? RecoveryComponentId, JsonElement? Rule = null, IReadOnlyList<Guid>? UnitIds = null)
{
    public const int MaxReason = 500;
}

/// <summary>The early salary releases of a run (slice S1.82a Build item 13): who, the projection, the share, the provisional tax and contributions, the amount paid and what is still to be taken off.</summary>
public interface IEarlySalaryService
{
    Task<PeopleResult> ListAsync(Guid runId, int? limit, int? offset, CancellationToken cancellationToken);
}

/// <summary>What is still to be taken off for one early release: the balance, and whether it is carried from an earlier period (a debt) or the release of the month being paid (pay already received).</summary>
public sealed record EarlyDue(Guid ReleaseId, decimal Balance, bool Carried);

/// <summary>What a regular run takes off for one early release and what it leaves for the next one.</summary>
public sealed record EarlyTaken(Guid ReleaseId, DateOnly? PeriodStart, decimal Balance, decimal Taken)
{
    public decimal CarriedForward => Balance - Taken;
}

/// <summary>The pure rules of early salary (slice S1.82a; CR-201, R-2096 to R-2101). Exact decimals; every number is the customer's.</summary>
public static class EarlySalaryRules
{
    private const string P = "errors.hrm.pay.early.";
    private const string Required = "errors.hrm.field.required";
    public const string ReleaseDateOutside = P + "release_date";
    public const string ShareOrCap = P + "share_or_cap";
    public const string ShareRange = P + "share_range";
    public const string CapPositive = P + "cap_positive";
    private const decimal MaxAmount = 999_999_999_999_999.9999m; // numeric(19,4)
    public const string ReasonLong = P + "reason_long";
    public const string PaymentComponent = P + "payment_component";
    public const string RecoveryComponent = P + "recovery_component";
    public const string WhoOnce = P + "who_once";
    public const string RuleInvalid = P + "rule_invalid";
    public const string UnitUnknown = P + "unit_unknown";

    /// <summary>The provider of the balances a regular run takes off (its items reach the engine's early salary step only).</summary>
    public const string Provider = "early_release";

    /// <summary>The provider name of the days assumed as the shift plan says.</summary>
    public const string ProjectionProvider = "projection";

    /// <summary>The problems of the request by field (the components are checked against the company's data by the service).</summary>
    public static Dictionary<string, string[]> Validate(EarlySalaryInput input, bool named, DateOnly today, DateOnly periodStart, DateOnly periodEnd, int decimals)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Fail(string field, string key) => errors["earlySalary." + field] = [key];
        if (input.ReleaseDate is not { } day)
        {
            Fail("releaseDate", Required);
        }
        else if (day < today || day < periodStart || day > periodEnd)
        {
            Fail("releaseDate", ReleaseDateOutside); // R-2173: from the day the run is made to the period's last day; a month that ended is paid by its regular run
        }

        if ((input.SharePercent is null) == (input.CapAmount is null))
        {
            Fail("sharePercent", ShareOrCap);
        }
        else if (input.SharePercent is { } share && (share <= 0m || share > 100m || decimal.Round(share, 6) != share))
        {
            Fail("sharePercent", ShareRange);
        }
        else if (input.CapAmount is { } cap && (cap <= 0m || cap > MaxAmount || decimal.Round(cap, decimals) != cap))
        {
            Fail("capAmount", CapPositive);
        }

        var reason = input.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            Fail("reason", Required);
        }
        else if (reason.Length > EarlySalaryInput.MaxReason)
        {
            Fail("reason", ReasonLong);
        }

        if (input.PaymentComponentId is null)
        {
            Fail("paymentComponentId", Required);
        }

        if (input.RecoveryComponentId is null)
        {
            Fail("recoveryComponentId", Required);
        }

        if ((named ? 1 : 0) + (input.Rule is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? 1 : 0) + (input.UnitIds is { Count: > 0 } ? 1 : 0) != 1)
        {
            errors["employmentIds"] = [WhoOnce];
        }

        return errors;
    }

    /// <summary>The amount paid early: the share of the projected net, rounded as the run rounds, or the projected net up to the cap; never more than the net, never below zero.</summary>
    public static decimal Share(decimal projectedNet, decimal? sharePercent, decimal? capAmount, int decimals, MidpointRounding mode)
    {
        if (projectedNet <= 0m)
        {
            return 0m;
        }

        var amount = sharePercent is { } share ? PayRounding.Line(PayRounding.Internal(projectedNet * share / 100m), decimals, mode) : Math.Min(projectedNet, capAmount ?? 0m);
        return Math.Clamp(amount, 0m, projectedNet);
    }

    /// <summary>
    /// What a regular run takes off, in order: this month's release first, whole up to the net (it is pay already received, no cap); then balances carried from earlier months, oldest first and in part
    /// (R-2096), up to what the recovery cap leaves after the loan installments (R-2097), or up to the net when the company set no cap (R-2098). The net never goes below zero.
    /// </summary>
    /// <param name="due">The balances, this month's release first, then the carried ones oldest first.</param>
    /// <param name="net">The net before anything is taken off for an early release.</param>
    /// <param name="gross">The gross earnings the cap is a share of.</param>
    /// <param name="loansTaken">The loan installments taken under the same cap.</param>
    /// <param name="capPercent">The company's recovery cap, null when not set.</param>
    /// <param name="decimals">The currency's decimals: a part taken under the cap is cut to them, never rounded above the cap.</param>
    public static IReadOnlyList<decimal> Take(IReadOnlyList<EarlyDue> due, decimal net, decimal gross, decimal loansTaken, decimal? capPercent, int decimals)
    {
        ArgumentNullException.ThrowIfNull(due);
        var left = Math.Max(0m, net);
        decimal? room = capPercent is > 0m ? Math.Max(0m, PayRounding.Internal(Math.Max(0m, gross) * capPercent.Value / 100m) - loansTaken) : null;
        var taken = new List<decimal>(due.Count);
        foreach (var d in due)
        {
            var most = d.Carried && room is { } r ? Math.Min(r, left) : left;
            var amount = Math.Min(d.Balance, decimal.Round(most, decimals, MidpointRounding.ToZero));
            taken.Add(amount);
            left -= amount;
            if (d.Carried && room is not null)
            {
                room -= amount;
            }
        }

        return taken;
    }

    /// <summary>The provisional income tax and the employee's provisional contributions of a projection: its statutory deduction lines by the flags of their component versions (shown, never booked).</summary>
    public static (decimal Tax, decimal Contributions) Provisional(PaySnapshot snapshot, PayCalculation projection)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(projection);
        var flags = snapshot.Components.ToDictionary(c => c.ComponentId, c => c.Versions.LastOrDefault(v => v.ValidFrom <= snapshot.Run.PeriodEnd)?.Flags);
        decimal Sum(string flag) => projection.Lines.Where(l => l.Statutory && l.Kind == "deduction" && flags.GetValueOrDefault(l.ComponentId) is { } f && f.TryGetValue(flag, out var on) && on)
            .Sum(l => l.Amount);
        return (Sum(TaxCalculation.IncomeTaxFlag), Sum(ContributionCalculation.ContributionFlag));
    }

    /// <summary>
    /// Whether a day after <paramref name="end"/> and before the first day in the other company can still be paid by the first one (review S1.92 M1, R-2780): it lies in none of the <paramref name="paid"/> spans, whose
    /// ends are both included.
    /// </summary>
    public static bool DayLeft(DateOnly end, DateOnly firstDayElsewhere, IReadOnlyCollection<(DateOnly Start, DateOnly End)> paid)
    {
        ArgumentNullException.ThrowIfNull(paid);
        var day = end.AddDays(1);
        while (day < firstDayElsewhere)
        {
            var over = paid.Where(s => s.Start <= day && s.End >= day).Select(s => s.End).DefaultIfEmpty(end).Max();
            if (over < day)
            {
                return true;
            }

            day = over.AddDays(1);
        }

        return false;
    }
}
