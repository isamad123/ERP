using System.Globalization;

namespace Erp.Hrm.Application.Learning;

/// <summary>An active bond as the recovery rules see it (slice S1.50b, Build item 7; FR-HRM-LND-06, CR-113 Q4): every figure is the customer's own entry.</summary>
public sealed record BondTerms(Guid BondId, decimal Amount, string CurrencyCode, DateOnly From, DateOnly Until, string Rule);

/// <summary>What recovering one bond on a last working day comes to, and why (steps are plain facts, never a statutory value).</summary>
public sealed record BondRecovery(Guid BondId, decimal Amount, int TotalMonths, int ServedMonths, string Rule, IReadOnlyList<string> Steps);

/// <summary>
/// Training bond recovery on leaving (slice S1.50b item 7; LND-06, FR-XM-29, CR-113 Q4). A bond whose obligation has run out by the last working day recovers nothing.
/// Rule <c>full</c> recovers the whole amount; <c>pro_rata</c> recovers the share of the obligation's whole months not served: the obligation counts whole months from its first
/// day to its last day inclusive, the months served count whole months from its first day to the last working day inclusive. Amounts are exact decimals rounded to four places
/// (numeric(19,4), banker's rounding); nothing here is a statutory value or a default amount.
/// </summary>
public static class BondRules
{
    public const string Active = "active";
    public const string Fulfilled = "fulfilled";
    public const string Recovered = "recovered";
    public const string Waived = "waived";
    public const string Full = "full";
    public const string ProRata = "pro_rata";

    public const string AmountPositive = "errors.hrm.bond.amount_positive";
    public const string PeriodInvalid = "errors.hrm.bond.period_invalid";
    public const string RuleInvalid = "errors.hrm.bond.rule_invalid";
    public const string CurrencyInvalid = "errors.hrm.bond.currency_invalid";
    public const string EmploymentNotFound = "errors.hrm.bond.employment_not_found";
    public const string EnrolmentMismatch = "errors.hrm.bond.enrolment_mismatch";
    public const string ReasonRequired = "errors.hrm.bond.reason_required";
    public const string NotActive = "errors.hrm.bond.not_active";
    public const string WaiverPending = "errors.hrm.bond.waiver_pending";
    public const string OwnBond = "errors.hrm.bond.own_bond";
    public const string InSettlement = "errors.hrm.bond.in_settlement";
    public const string CurrenciesDiffer = "errors.hrm.bond.currencies_differ";
    public const string NoteTooLong = "errors.hrm.bond.note_too_long";

    public static IReadOnlyList<string> Rules { get; } = [Full, ProRata];

    /// <summary>Whole months from the first day to the day after the last day (both ends included): 2026-01-01 to 2026-12-31 is 12.</summary>
    public static int WholeMonths(DateOnly first, DateOnly last)
    {
        var end = last.AddDays(1);
        if (end <= first)
        {
            return 0;
        }

        var months = ((end.Year - first.Year) * 12) + end.Month - first.Month;
        return end.Day < first.Day ? months - 1 : months;
    }

    /// <summary>True when the obligation still runs after the last working day (the same test the database makes for the settlement, ck_final_settlements_bond_recovery).</summary>
    public static bool RunsPast(DateOnly until, DateOnly lastWorkingDay) => until > lastWorkingDay;

    public static BondRecovery Recover(BondTerms bond, DateOnly lastWorkingDay)
    {
        ArgumentNullException.ThrowIfNull(bond);
        var total = WholeMonths(bond.From, bond.Until);
        var served = Math.Clamp(WholeMonths(bond.From, lastWorkingDay), 0, total);
        var steps = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"bond {bond.Amount} {bond.CurrencyCode}, obligation {bond.From:yyyy-MM-dd} to {bond.Until:yyyy-MM-dd} ({total} whole months), rule {bond.Rule}"),
        };
        if (!RunsPast(bond.Until, lastWorkingDay))
        {
            steps.Add("the obligation ended on or before the last working day: nothing to recover");
            return new BondRecovery(bond.BondId, 0m, total, served, bond.Rule, steps);
        }

        decimal amount;
        if (bond.Rule == ProRata)
        {
            amount = total <= 0 ? bond.Amount : decimal.Round(bond.Amount * (total - served) / total, 4, MidpointRounding.ToEven);
            steps.Add(string.Create(CultureInfo.InvariantCulture, $"pro rata: {total - served} of {total} whole months not served = {amount}"));
        }
        else
        {
            amount = bond.Amount;
            steps.Add("full: the whole bond is recovered");
        }

        return new BondRecovery(bond.BondId, amount, total, served, bond.Rule, steps);
    }
}

/// <summary>A bond as HR enters it (the amount is the customer's own value).</summary>
public sealed record BondInput(Guid? EmploymentId, Guid? EnrolmentId, decimal? Amount, string? CurrencyCode, DateOnly? ObligationFrom, DateOnly? ObligationUntil, string? RecoveryRule, string? Note);

/// <summary>Why a bond is to be waived.</summary>
public sealed record BondWaiverInput(string? Reason, long? RowVersion);

/// <summary>Bonds: made by HR, waived by approval, recovered through the final settlement only (slice S1.50b item 7).</summary>
public interface IBondService
{
    Task<Erp.Hrm.Application.People.PeopleResult> CreateAsync(BondInput input, CancellationToken cancellationToken);

    Task<Erp.Hrm.Application.People.PeopleResult> ListAsync(string? status, Guid? employmentId, int? limit, CancellationToken cancellationToken);

    Task<Erp.Hrm.Application.People.PeopleResult> RecoveryAsync(Guid bondId, DateOnly? lastWorkingDay, CancellationToken cancellationToken);

    Task<Erp.Hrm.Application.People.PeopleResult> RequestWaiverAsync(Guid bondId, BondWaiverInput input, CancellationToken cancellationToken);
}
