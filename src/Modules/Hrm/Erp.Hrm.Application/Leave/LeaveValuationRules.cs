using System.Globalization;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Leave;

/// <summary>What a leave policy lets be paid out of one balance: the units, why, and which of the four cases it was (R-199; shared by the settlement and the valuation).</summary>
public sealed record EncashmentDecision(EncashmentCase Case, decimal Units, string Why);

/// <summary>The four cases of a leave type's balance against its policy.</summary>
public enum EncashmentCase
{
    /// <summary>No leave policy names the type: nothing is known about payout.</summary>
    NoRule,

    /// <summary>The policy names the type but does not pay it out: it lapses.</summary>
    NotPayable,

    /// <summary>Payable, but nothing is left.</summary>
    Empty,

    /// <summary>Units to pay out (the whole balance, or up to the cap).</summary>
    Payable,
}

/// <summary>The encashment decision of one balance. One rule for the final settlement (S1.43) and for the leave liability value (R-199): the value is never worked out by a second rule.</summary>
public static class LeaveEncashmentRules
{
    public static EncashmentDecision Decide(LeaveTypeRules? rules, decimal balance)
    {
        if (rules is null)
        {
            return new EncashmentDecision(EncashmentCase.NoRule, 0m, "no leave policy names this type: nothing is paid out");
        }

        if (!rules.HasEncashment)
        {
            return new EncashmentDecision(EncashmentCase.NotPayable, 0m, "the leave policy does not pay this type out: it lapses");
        }

        if (balance <= 0m)
        {
            return new EncashmentDecision(EncashmentCase.Empty, 0m, "nothing left to pay out");
        }

        if (rules.EncashmentCap is { } cap && balance > cap)
        {
            return new EncashmentDecision(EncashmentCase.Payable, cap, string.Create(CultureInfo.InvariantCulture, $"paid out up to the cap {cap}"));
        }

        return new EncashmentDecision(EncashmentCase.Payable, balance,
            rules.EncashmentCap is { } c ? string.Create(CultureInfo.InvariantCulture, $"within the cap {c}") : "no cap: the whole balance");
    }
}

/// <summary>One leave ledger entry of one type as <see cref="LeaverLeave"/> reads it; <see cref="YearEnd"/> marks an entry that closes its leave year (carried out, paid out, lapsed), not the days carried in.</summary>
public sealed record LeaverEntry(int LeaveYear, DateOnly Date, string Kind, decimal Quantity, bool YearEnd);

/// <summary>
/// What a person who leaves is owed for one leave type (S1.83b, M2 of its review): the same whether the year end was confirmed before or after the settlement. The balance is that of the leave year on the
/// last working day as if no year end had been entered; the leave policy decides on it (<see cref="LeaveEncashmentRules"/>), so what a year end lapsed or paid out for a person it took to be staying is
/// decided again for the leaver. A payout the year end entered on or after the last day reaches no pay run (<c>ILeaveEncashments</c> leaves it out), so the settlement pays it and does not enter it again.
/// Days left in an earlier leave year wait for its year end, which says how many are carried, paid out or lapse; once it is closed, days it left behind are days no policy decided on.
/// The one rule of the final settlement and of the liability of a person who has left.
/// </summary>
public static class LeaverLeave
{
    public static IReadOnlyList<LeavePayout> Payouts(Guid leaveTypeId, string code, string unit, LeaveTypeRules? rules, int leaveYear, DateOnly lastDay, IReadOnlyCollection<LeaverEntry> entries, IReadOnlySet<int> closedYears)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(closedYears);
        var payouts = new List<LeavePayout>();

        // The payout of an earlier year end that was entered on or after the last day.
        foreach (var earlier in entries.Where(e => e.YearEnd && e.Kind == "encashment" && e.LeaveYear < leaveYear && e.Date >= lastDay).GroupBy(e => e.LeaveYear).OrderBy(g => g.Key))
        {
            var units = -earlier.Sum(e => e.Quantity);
            if (units > 0m)
            {
                payouts.Add(new LeavePayout(leaveTypeId, code, unit, earlier.Key, units, units, "paid out by the year end and not paid by a pay run before the last working day") { LedgerUnits = 0m });
            }
        }

        foreach (var before in entries.Where(e => e.LeaveYear < leaveYear).GroupBy(e => e.LeaveYear).OrderBy(g => g.Key))
        {
            var left = before.Sum(e => e.Quantity);
            if (left > 0m)
            {
                var closed = closedYears.Contains(before.Key);
                payouts.Add(new LeavePayout(leaveTypeId, code, unit, before.Key, left, 0m, closed ? "left behind by the year end: no leave policy decided on them" : "no year end has closed this leave year yet: confirm it first")
                {
                    WaitsForYearEnd = !closed, Undecided = closed,
                });
            }
        }

        var made = entries.Where(e => e.LeaveYear == leaveYear && !e.YearEnd && e.Date <= lastDay).ToList();
        if (made.Count == 0)
        {
            return payouts;
        }

        var balance = made.Sum(e => e.Quantity);
        var decision = LeaveEncashmentRules.Decide(rules, balance);
        var closing = entries.Where(e => e.LeaveYear == leaveYear && e.YearEnd).ToList();
        var paidByYearEnd = -closing.Where(e => e.Kind == "encashment").Sum(e => e.Quantity);
        payouts.Add(new LeavePayout(leaveTypeId, code, unit, leaveYear, balance, decision.Units, decision.Why)
        {
            LedgerYear = closing.Count == 0 ? leaveYear : leaveYear + 1,
            LedgerUnits = Math.Max(0m, decision.Units - paidByYearEnd),
            Undecided = decision.Case == EncashmentCase.NoRule && balance > 0m,
        });
        return payouts;
    }
}

/// <summary>One employee's leave liability value (R-199, R-502): <see cref="Valued"/> with an amount, <see cref="NotPayable"/> (nothing the policy pays out: no liability) or <see cref="CannotValue"/> with the reason. Never zero for a missing rule.</summary>
public sealed record LeaveEmployeeValue(string Status, decimal? Amount, string? CurrencyCode, string? ReasonKey, IReadOnlyList<LeavePayout> Payouts)
{
    public const string Valued = "valued";
    public const string NotPayable = "not_payable";
    public const string CannotValue = "cannot_value";
}

/// <summary>The valuation of one employee's leave balances: the S1.43 leave encashment formula on the payable units, over the final settlement policy's wage rule (no formula of its own).</summary>
public static class LeaveValuation
{
    public const string NoLeavePolicy = "errors.hrm.leave.value.no_leave_policy";

    /// <summary>S1.75b (review M4, R-2183): the salary is agreed in another currency than the pay group pays in; the days are not valued.</summary>
    public const string WageCurrency = Erp.Hrm.Application.Payroll.PayPeriodRateRules.WageOtherCurrency;

    /// <param name="frozen">The facts: one payout per leave type with a balance above zero (units are what the leave policy lets be paid out), the final settlement policy, the wage.</param>
    /// <param name="typesWithoutPolicy">Leave types with a balance above zero that no leave policy names.</param>
    /// <param name="otherCurrency">Whether the wage is agreed in another currency than the person's pay group pays in.</param>
    public static LeaveEmployeeValue Value(LeaveEncashmentFrozen frozen, IReadOnlyCollection<string> typesWithoutPolicy, bool otherCurrency = false)
    {
        ArgumentNullException.ThrowIfNull(frozen);
        ArgumentNullException.ThrowIfNull(typesWithoutPolicy);
        if (typesWithoutPolicy.Count > 0)
        {
            return new LeaveEmployeeValue(LeaveEmployeeValue.CannotValue, null, frozen.Currency, NoLeavePolicy, frozen.Payouts);
        }

        if (otherCurrency)
        {
            return new LeaveEmployeeValue(LeaveEmployeeValue.CannotValue, null, frozen.Currency, WageCurrency, frozen.Payouts);
        }

        var outcome = SettlementCalculation.LeaveEncashment(frozen);
        return outcome.Status switch
        {
            SettlementLineOutcome.Calculated => new LeaveEmployeeValue(LeaveEmployeeValue.Valued, outcome.Amount, outcome.CurrencyCode, null, frozen.Payouts),
            SettlementLineOutcome.NotApplicable => new LeaveEmployeeValue(LeaveEmployeeValue.NotPayable, null, outcome.CurrencyCode, outcome.ReasonKey, frozen.Payouts),
            _ => new LeaveEmployeeValue(LeaveEmployeeValue.CannotValue, null, outcome.CurrencyCode, outcome.ReasonKey, frozen.Payouts),
        };
    }

    /// <summary>The totals by currency of the valued employees (never added across currencies).</summary>
    public static IReadOnlyList<(string Currency, decimal Amount)> TotalsByCurrency(IEnumerable<LeaveEmployeeValue> values) =>
        [.. values.Where(v => v.Status == LeaveEmployeeValue.Valued && v.Amount is not null)
            .GroupBy(v => v.CurrencyCode ?? string.Empty, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Sum(v => v.Amount!.Value)))];
}
