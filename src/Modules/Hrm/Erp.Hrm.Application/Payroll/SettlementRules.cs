using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The settlement's wage: the components whose version carries one of <see cref="Include"/> and none of <see cref="Exclude"/> (fixed amounts of the compensation on the last day).</summary>
public sealed record SettlementWageRule(IReadOnlyList<string> Include, IReadOnlyList<string> Exclude);

/// <summary>Notice money: per separation kind <c>pay</c> (the employer pays the notice not given), <c>recover</c> (the leaver pays the shortfall) or <c>none</c>; the formula of one amount.</summary>
public sealed record SettlementNoticeRule(IReadOnlyDictionary<string, string> ByKind, string Formula);

/// <summary>Leave encashment at separation: the formula of one leave type's amount from its units.</summary>
public sealed record SettlementLeaveRule(string Formula);

/// <summary>The <c>final_settlement</c> policy (CR-099 S1.43 detail c): the component of each line kind, the wage, the optional notice and leave rules and rounding. No default.</summary>
public sealed record SettlementRule(
    IReadOnlyDictionary<string, string> Components, SettlementWageRule? Wage, SettlementNoticeRule? Notice, SettlementLeaveRule? Leave, decimal RoundingUnit, string RoundingMode);

/// <summary>
/// The policy type <c>final_settlement</c> (slice S1.43, CR-099 S1.43 detail c; FR-HRM-PAY-26): which pay component pays or recovers each kind of settlement line, the wage the
/// notice and leave formulas read, the notice money by separation kind and its formula, the leave encashment formula and rounding. Every value comes from the customer or
/// a pack a payroll professional validated: nothing has a default (AS-4, R-002, R-185). Formulas read only <c>$wage</c>, <c>$days</c> (notice) or <c>$units</c> (leave).
/// </summary>
public static class FinalSettlementPolicy
{
    public const string PolicyType = SettlementEvents.PolicyType;
    public const string Pay = "pay";
    public const string Recover = "recover";
    public const string NoMoney = "none";
    public const string WageInput = "wage";
    public const string DaysInput = "days";
    public const string UnitsInput = "units";

    private const string K = "errors.hrm.settlement.policy.";
    public const string Fields = K + "fields";
    public const string FormulaNames = K + "formula_names";
    public const string KindUnknown = K + "kind_unknown";
    public const string RoundingUnitNotPositive = K + "rounding_unit_not_positive";

    public static IReadOnlyList<string> CheckKeys { get; } = [Fields, FormulaNames, KindUnknown, RoundingUnitNotPositive];

    /// <summary>The line kinds a policy may map to a component (every kind but pending salary: the run pays it).</summary>
    public static IReadOnlyList<string> ComponentKinds { get; } =
        ["leave_encashment", "gratuity", "notice_pay", "notice_recovery", "loan_recovery", "advance_recovery", "bond_recovery", "bonus", "tax_adjustment", "pf_payout", "other", "asset_recovery"];

    public static SettlementRule Read(JsonElement p)
    {
        static IReadOnlyList<string> List(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : [];

        var components = p.GetProperty("components").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal);
        SettlementWageRule? wage = p.TryGetProperty("wage", out var w) && w.ValueKind == JsonValueKind.Object ? new(List(w, "include"), List(w, "exclude")) : null;
        SettlementNoticeRule? notice = p.TryGetProperty("notice", out var n) && n.ValueKind == JsonValueKind.Object
            ? new(n.GetProperty("byKind").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal), n.GetProperty("formula").GetString()!)
            : null;
        SettlementLeaveRule? leave = p.TryGetProperty("leaveEncashment", out var l) && l.ValueKind == JsonValueKind.Object ? new(l.GetProperty("formula").GetString()!) : null;
        var r = p.GetProperty("rounding");
        return new SettlementRule(components, wage, notice, leave, r.GetProperty("unit").GetDecimal(), r.GetProperty("mode").GetString()!);
    }

    /// <summary>The checks beyond the schema: a formula names only its inputs, a notice or leave rule needs the wage, kinds are known, the rounding unit is positive.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        if (p.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            foreach (var kind in c.EnumerateObject().Where(k => !ComponentKinds.Contains(k.Name, StringComparer.Ordinal)))
            {
                errors["components." + kind.Name] = [KindUnknown];
            }
        }

        var hasWage = p.TryGetProperty("wage", out var w) && w.ValueKind == JsonValueKind.Object;
        void Formula(JsonElement section, string where, string input)
        {
            if (!section.TryGetProperty("formula", out var f) || f.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var (tree, problems) = FormulaLanguage.Parse(f.GetString());
            if (tree is null || problems.Count > 0)
            {
                errors[where + ".formula"] = [.. problems.Select(x => x.ErrorKey).DefaultIfEmpty(FormulaNames).Distinct()];
                return;
            }

            var (components, inputs) = FormulaLanguage.Names(tree);
            if (components.Count > 0 || inputs.Any(i => i != WageInput && i != input))
            {
                errors[where + ".formula"] = [FormulaNames];
            }

            if (!hasWage && inputs.Contains(WageInput))
            {
                errors["wage"] = [Fields];
            }
        }

        if (p.TryGetProperty("notice", out var n) && n.ValueKind == JsonValueKind.Object)
        {
            Formula(n, "notice", DaysInput);
            if (n.TryGetProperty("byKind", out var byKind) && byKind.ValueKind == JsonValueKind.Object)
            {
                foreach (var kind in byKind.EnumerateObject().Where(k => !Separations.SeparationKinds.Contains(k.Name)))
                {
                    errors["notice.byKind." + kind.Name] = [KindUnknown];
                }
            }
        }

        if (p.TryGetProperty("leaveEncashment", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            Formula(l, "leaveEncashment", UnitsInput);
        }

        if (p.TryGetProperty("rounding", out var r) && r.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.Number && u.GetDecimal() <= 0m)
        {
            errors["rounding.unit"] = [RoundingUnitNotPositive];
        }

        return errors;
    }

    /// <summary>The separation kinds a notice rule may name (the separations' own list).</summary>
    private static class Separations
    {
        public static readonly HashSet<string> SeparationKinds = new(Erp.Hrm.Contracts.Separations.SeparationStatuses.Kinds, StringComparer.Ordinal);
    }
}

/// <summary>The checks of the <c>final_settlement</c> policy type beyond its schema (registered with the policy services).</summary>
public sealed class FinalSettlementCheck : IPolicyParameterCheck
{
    public string PolicyType => FinalSettlementPolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => FinalSettlementPolicy.Check(parameters);
}

/// <summary>One amount of the wage on the last day: the component, its kind, the flags of its version and the fixed amount (null when the compensation line has none).</summary>
public sealed record SettlementWagePart(string Component, string Kind, IReadOnlyList<string> Flags, decimal? Amount);

/// <summary>What the notice calculation reads: the policy (null: none applies), the separation's kind, notice days, last working day, submission, a waiver, and the wage parts.</summary>
public sealed record NoticeFrozen(
    string? PolicyCode, Guid? PolicyVersionId, SettlementRule? Rule, string? RuleProblem, string SeparationKind, DateOnly SubmittedOn, int NoticeDays, DateOnly LastWorkingDay,
    string? WaivedReason, string? Currency, IReadOnlyList<SettlementWagePart> WageParts);

/// <summary>What the leave encashment calculation reads: the policy, the leave types with their units to pay out, and the wage parts.</summary>
public sealed record LeaveEncashmentFrozen(
    string? PolicyCode, Guid? PolicyVersionId, SettlementRule? Rule, string? RuleProblem, IReadOnlyList<LeavePayout> Payouts, string? Waiting, string? Currency, IReadOnlyList<SettlementWagePart> WageParts);

/// <summary>One leave type's payout at separation: the balance on the last working day, the units the leave policy lets be paid out (its encashment cap) and why.</summary>
public sealed record LeavePayout(Guid LeaveTypeId, string LeaveTypeCode, string Unit, int LeaveYear, decimal Balance, decimal Units, string Explanation)
{
    /// <summary>The leave year the payout is entered in: the one that holds the days (S1.83b, R-2147: the next one once a year end carried them over).</summary>
    public int LedgerYear { get; init; } = LeaveYear;

    /// <summary>The units the payout takes out of the ledger: less than <see cref="Units"/> when a year end entered its own payout and no pay run pays it to a leaver.</summary>
    public decimal LedgerUnits { get; init; } = Units;

    /// <summary>Days are left and no leave policy names the type: nothing is paid for want of a rule, and what was set aside for them stays (R-2145).</summary>
    public bool Undecided { get; init; }

    /// <summary>An earlier leave year still holds these days and no year end has closed it: what becomes of them is not known yet, so the line waits (S1.83b, R-2147).</summary>
    public bool WaitsForYearEnd { get; init; }
}

/// <summary>The answer of a pure settlement calculation: the line kind, status, amount, reason and steps (the <see cref="SettlementLineOutcome"/> of the contract).</summary>
public static class SettlementCalculation
{
    private const string P = "errors.hrm.settlement.";
    public const string NoRule = P + "no_rule";
    public const string RuleInvalid = P + "rule_invalid";
    public const string NoticeKindMissing = P + "notice_kind_missing";
    public const string NoticeRuleMissing = P + "notice_rule_missing";
    public const string NoShortfall = P + "no_notice_shortfall";
    public const string ShortfallWaived = P + "notice_shortfall_waived";
    public const string NoticeNotThisWay = P + "notice_other_direction";
    public const string NoWage = P + "no_wage";
    public const string WageNotFixed = P + "wage_not_fixed";
    public const string FormulaFailed = P + "formula_failed";
    public const string LeaveRuleMissing = P + "leave_rule_missing";
    public const string NothingToEncash = P + "nothing_to_encash";
    public const string LeaveWaits = P + "leave_waits_for_separation";
    public const string LeaveWaitsForYearEnd = P + "leave_waits_for_year_end";

    public static IReadOnlyList<string> ProblemKeys { get; } =
        [NoRule, RuleInvalid, NoticeKindMissing, NoticeRuleMissing, NoShortfall, ShortfallWaived, NoticeNotThisWay, NoWage, WageNotFixed, FormulaFailed, LeaveRuleMissing, NothingToEncash, LeaveWaits, LeaveWaitsForYearEnd];

    /// <summary>
    /// Notice money for one direction (<paramref name="kind"/> <c>notice_pay</c> or <c>notice_recovery</c>): the days of notice not given (the full notice from the submission,
    /// less the days to the last working day; the separation's own rule, S1.25b), the direction the policy names for the separation kind, then its formula on <c>$days</c>
    /// and <c>$wage</c>. A waived shortfall, no shortfall or the other direction is "not applicable" with zero; no policy, or a kind the policy does not name while days
    /// are owed, is "rule missing" (never zero, ruling Q1).
    /// </summary>
    public static SettlementLineOutcome Notice(string kind, NoticeFrozen f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var steps = new List<string>();
        var full = f.SubmittedOn.AddDays(f.NoticeDays);
        var days = f.LastWorkingDay < full ? full.DayNumber - f.LastWorkingDay.DayNumber : 0;
        steps.Add(Invariant($"notice {f.NoticeDays} days from {f.SubmittedOn:yyyy-MM-dd}: full notice to {full:yyyy-MM-dd}, last working day {f.LastWorkingDay:yyyy-MM-dd}, {days} days not given"));
        if (days == 0)
        {
            return Out(kind, SettlementLineOutcome.NotApplicable, 0m, NoShortfall, null, f, steps);
        }

        if (f.WaivedReason is not null)
        {
            steps.Add("the shortfall was waived: " + f.WaivedReason);
            return Out(kind, SettlementLineOutcome.NotApplicable, 0m, ShortfallWaived, null, f, steps);
        }

        if (f.PolicyVersionId is null)
        {
            return Out(kind, SettlementLineOutcome.RuleMissing, null, f.RuleProblem ?? NoRule, "no final_settlement policy applies on the last working day", f, steps);
        }

        if (f.Rule is null)
        {
            return Out(kind, SettlementLineOutcome.Incomplete, null, f.RuleProblem ?? RuleInvalid, null, f, steps);
        }

        steps.Add(Invariant($"policy {f.PolicyCode} (version {f.PolicyVersionId})"));
        if (f.Rule.Notice is not { } notice)
        {
            return Out(kind, SettlementLineOutcome.RuleMissing, null, NoticeRuleMissing, "the policy has no notice rule", f, steps);
        }

        if (!notice.ByKind.TryGetValue(f.SeparationKind, out var direction))
        {
            return Out(kind, SettlementLineOutcome.RuleMissing, null, NoticeKindMissing, "the notice rule does not name separation kind " + f.SeparationKind, f, steps);
        }

        var wanted = kind == "notice_pay" ? FinalSettlementPolicy.Pay : FinalSettlementPolicy.Recover;
        steps.Add(Invariant($"separation kind {f.SeparationKind}: {direction}"));
        if (direction != wanted)
        {
            return Out(kind, SettlementLineOutcome.NotApplicable, 0m, NoticeNotThisWay, null, f, steps);
        }

        return Amount(kind, f.Rule, notice.Formula, FinalSettlementPolicy.DaysInput, days, f.WageParts, f.Currency, f.PolicyCode, f.PolicyVersionId, steps);
    }

    /// <summary>
    /// Leave encashment: the sum over the leave types of the formula on <c>$units</c> and <c>$wage</c>. Nothing to pay out is "not applicable" with zero; units to pay out
    /// without a leave rule are "rule missing"; a separation not yet completed (the balance is not final) is "incomplete" until the day after the last working day, and so is an earlier leave year with days
    /// left that no year end has closed (S1.83b, R-2147): HR confirms the year end first.
    /// </summary>
    public static SettlementLineOutcome LeaveEncashment(LeaveEncashmentFrozen f)
    {
        ArgumentNullException.ThrowIfNull(f);
        const string kind = "leave_encashment";
        var steps = new List<string>();
        if (f.Waiting is not null)
        {
            steps.Add(f.Waiting);
            return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, f.Currency, LeaveWaits, f.PolicyCode, f.PolicyVersionId, steps);
        }

        foreach (var p in f.Payouts)
        {
            steps.Add(Invariant($"{p.LeaveTypeCode} ({p.LeaveYear}): balance {p.Balance} {p.Unit} on the last working day; {p.Explanation}: {p.Units} to pay out"));
        }

        if (f.Payouts.Any(p => p.WaitsForYearEnd))
        {
            return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, f.Currency, LeaveWaitsForYearEnd, f.PolicyCode, f.PolicyVersionId, steps);
        }

        var units = f.Payouts.Where(p => p.Units > 0m).ToList();
        if (units.Count == 0)
        {
            return new SettlementLineOutcome(kind, SettlementLineOutcome.NotApplicable, 0m, f.Currency, NothingToEncash, f.PolicyCode, f.PolicyVersionId, steps);
        }

        if (f.PolicyVersionId is null)
        {
            steps.Add("no final_settlement policy applies on the last working day");
            return new SettlementLineOutcome(kind, SettlementLineOutcome.RuleMissing, null, f.Currency, f.RuleProblem ?? NoRule, null, null, steps);
        }

        if (f.Rule is null)
        {
            return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, f.Currency, f.RuleProblem ?? RuleInvalid, f.PolicyCode, f.PolicyVersionId, steps);
        }

        steps.Add(Invariant($"policy {f.PolicyCode} (version {f.PolicyVersionId})"));
        if (f.Rule.Leave is not { } leave)
        {
            steps.Add("the policy has no leave encashment rule");
            return new SettlementLineOutcome(kind, SettlementLineOutcome.RuleMissing, null, f.Currency, LeaveRuleMissing, f.PolicyCode, f.PolicyVersionId, steps);
        }

        var total = 0m;
        foreach (var p in units)
        {
            var one = Amount(kind, f.Rule, leave.Formula, FinalSettlementPolicy.UnitsInput, p.Units, f.WageParts, f.Currency, f.PolicyCode, f.PolicyVersionId, steps);
            if (one.Status != SettlementLineOutcome.Calculated)
            {
                return one;
            }

            total += one.Amount!.Value;
        }

        steps.Add(Invariant($"leave encashment: {total} {f.Currency}"));
        return new SettlementLineOutcome(kind, SettlementLineOutcome.Calculated, total, f.Currency, null, f.PolicyCode, f.PolicyVersionId, steps);
    }

    /// <summary>The wage of the rule from the parts (fixed amounts only), then the formula on the input, never below zero, rounded by the rule.</summary>
    private static SettlementLineOutcome Amount(
        string kind, SettlementRule rule, string formula, string input, decimal value, IReadOnlyList<SettlementWagePart> parts, string? currency, string? code, Guid? version, List<string> steps)
    {
        var (tree, _) = FormulaLanguage.Parse(formula);
        var needsWage = tree is not null && FormulaLanguage.Names(tree).Inputs.Contains(FinalSettlementPolicy.WageInput);
        decimal wage = 0m;
        if (needsWage)
        {
            var w = rule.Wage;
            var counted = w is null ? [] : parts.Where(p => w.Include.Any(p.Flags.Contains) && !w.Exclude.Any(p.Flags.Contains) && p.Kind is "earning" or "deduction").ToList();
            if (counted.FirstOrDefault(p => p.Amount is null) is { } open)
            {
                steps.Add(open.Component + " has no fixed amount on the last working day");
                return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, currency, WageNotFixed, code, version, steps);
            }

            if (counted.Count == 0)
            {
                steps.Add(Invariant($"no compensation component flagged {string.Join(", ", w?.Include ?? [])} on the last working day"));
                return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, currency, NoWage, code, version, steps);
            }

            wage = counted.Sum(p => (p.Kind == "deduction" ? -1m : 1m) * p.Amount!.Value);
            steps.Add(Invariant($"wage (components flagged {string.Join(", ", w!.Include)}): {string.Join(" + ", counted.Select(p => Invariant($"{p.Component} {p.Amount}")))} = {wage}"));
        }

        decimal amount;
        var formulaSteps = new List<string>();
        try
        {
            amount = tree is null
                ? throw new FormulaEvaluationException(FormulaLanguage.Syntax)
                : FormulaLanguage.Evaluate(tree, _ => throw new FormulaEvaluationException(FormulaLanguage.Syntax),
                    name => name == FinalSettlementPolicy.WageInput ? wage : name == input ? value : throw new FormulaEvaluationException(FormulaLanguage.InputUnknown),
                    MidpointRounding.AwayFromZero, formulaSteps);
        }
        catch (FormulaEvaluationException e)
        {
            steps.Add(Invariant($"{formula}: {e.ErrorKey}"));
            return new SettlementLineOutcome(kind, SettlementLineOutcome.Incomplete, null, currency, FormulaFailed, code, version, steps);
        }

        amount = PayRounding.Internal(amount);
        steps.Add(Invariant($"{formula} with ${input} = {value}{(needsWage ? Invariant($", $wage = {wage}") : "")}: {amount}"));
        if (amount < 0m)
        {
            steps.Add(Invariant($"below zero ({amount}): 0"));
            amount = 0m;
        }

        var rounded = TaxCalculation.Round(amount, rule.RoundingUnit, rule.RoundingMode);
        if (rounded != amount)
        {
            steps.Add(Invariant($"rounding to {rule.RoundingUnit} ({rule.RoundingMode}): {amount} to {rounded}"));
        }

        return new SettlementLineOutcome(kind, SettlementLineOutcome.Calculated, rounded, currency, null, code, version, steps);
    }

    private static SettlementLineOutcome Out(string kind, string status, decimal? amount, string? reason, string? detail, NoticeFrozen f, List<string> steps)
    {
        if (detail is not null)
        {
            steps.Add(detail);
        }

        return new SettlementLineOutcome(kind, status, amount, f.Currency, reason, f.PolicyCode, f.PolicyVersionId, steps);
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A line as the completion rules read it.</summary>
public sealed record SettlementLineState(Guid Id, string Kind, string? Status, Guid? ComponentId, decimal Amount);

/// <summary>An open item as the completion rules read it: its source and key, whether it blocks, and its recorded resolution and status.</summary>
public sealed record SettlementItemState(string Source, string Key, bool Blocking, string? Resolution, string Status);

/// <summary>
/// The rules of completion and resolution of a final settlement (slice S1.43 Build items 1 and 2; FR-XM-29, ruling Q1). Pure: no clock, no database.
/// </summary>
public static class SettlementRules
{
    private const string P = "errors.hrm.settlement.";
    public const string ItemsOpen = P + "items_open";
    public const string LinesIncomplete = P + "lines_incomplete";
    public const string LineWithoutComponent = P + "line_without_component";
    public const string WriteOffWaiting = P + "writeoff_waiting";
    public const string NotCalculated = P + "not_calculated";
    public const string ResolutionNotAllowed = P + "resolution_not_allowed";
    public const string NothingLeftKey = P + "nothing_left";
    public const string CurrencyKey = P + "currency_differs";

    /// <summary>The open-item sources of the clearance contract (S1.25b) and the settlement's own unreturned assets.</summary>
    public static IReadOnlyList<string> Sources { get; } = ["clearance", "approval", "loans", "expenses", "benefit_claims", "assets", "tasks", "compliance", "early_salary", "field_tasks"];

    /// <summary>
    /// Which resolutions a source takes (CR-099 S1.43 detail b): a loan or advance is recovered by a settlement line or written off; an unreturned asset likewise; an expense
    /// claim is recovered only when the settlement run pays it (approved for payroll, its input in the run's period; the service checks, review S1.43 finding 3) or written off; a
    /// clearance task, another task the leaver owns or a compliance task of theirs is reassigned to a named person or written off; an approval task is reassigned (handed over in the approval engine) or written off; a request the leaver raised cannot be
    /// handed over and is written off (or withdrawn, after which it is gone). A benefit claim is never written off (R-3540): HR refuses it, or the company owes it and pays it; an expense claim only while it is a draft
    /// or nothing pays it any more (the service checks). S1.82a: a salary paid early and not balanced yet is recovered or written off, as a loan. A field task (G6) is given to somebody else on the page of the task; here it is only written off. Every write-off needs a reason and an approval.
    /// </summary>
    public static bool Allows(string source, string resolution, bool approvalRequest = false) => (source, resolution) switch
    {
        ("benefit_claims", SettlementStatuses.WrittenOff) => false, // R-3540: decided at its source, and what is approved is paid
        (_, SettlementStatuses.WrittenOff) => true,
        ("loans" or "assets" or "expenses" or "benefit_claims" or "early_salary", SettlementStatuses.Recovered) => true,
        ("clearance" or "tasks" or "compliance", SettlementStatuses.Reassigned) => true,
        ("approval", SettlementStatuses.Reassigned) => !approvalRequest,
        _ => false,
    };

    /// <summary>
    /// What stops a settlement from being sent for approval or approved (FR-XM-29, ruling Q1): an open item still blocking without a resolution (a write-off waiting is
    /// named on its own), a line whose rule is missing or incomplete, a line with an amount and no component to pay it, or no calculation yet. Empty: it may complete.
    /// </summary>
    public static IReadOnlyList<string> Problems(IReadOnlyList<SettlementLineState> lines, IReadOnlyList<SettlementItemState> items, bool calculated)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(items);
        var problems = new List<string>();
        if (!calculated)
        {
            problems.Add(NotCalculated);
        }

        if (items.Any(i => i.Status == "pending"))
        {
            problems.Add(WriteOffWaiting);
        }

        if (items.Any(i => i.Blocking && i.Status == "open"))
        {
            problems.Add(ItemsOpen);
        }

        if (lines.Any(l => l.Status is SettlementLineOutcome.RuleMissing or SettlementLineOutcome.Incomplete))
        {
            problems.Add(LinesIncomplete);
        }

        if (lines.Any(l => l.ComponentId is null && l.Amount != 0m))
        {
            problems.Add(LineWithoutComponent);
        }

        return problems;
    }

    /// <summary>The clearance status of a settlement that may complete: waived when any item was written off, cleared otherwise.</summary>
    public static string Clearance(IReadOnlyList<SettlementItemState> items) =>
        items.Any(i => i.Resolution == SettlementStatuses.WrittenOff && i.Status == "resolved") ? "waived" : "cleared";

    /// <summary>Whether a line kind takes money from the leaver (its component must be a deduction) or pays them (an earning).</summary>
    public static bool Recovers(string kind) => SettlementStatuses.RecoveryKinds.Contains(kind, StringComparer.Ordinal);
}

/// <summary>The merge fields the settlement gives the statement and the full-and-final letter (slice S1.43 Build item 4); every amount is salary class (FR-HRM-DOC-08).</summary>
public static class SettlementLetterCatalog
{
    public const string Prefix = "settlement.";

    public static IReadOnlyList<string> Amounts { get; } =
        ["gross", "deductions", "net_amount", "gratuity", "leave_encashment", "notice_pay", "notice_recovery", "loan_recovery", "asset_recovery", "other_payments", "other_recoveries"];

    public static IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new(Prefix + "last_working_day", "text", TemplateFieldClasses.General),
        new(Prefix + "separation_kind", "text", TemplateFieldClasses.General),
        new(Prefix + "run_no", "text", TemplateFieldClasses.General),
        new(Prefix + "currency", "text", TemplateFieldClasses.General),
        .. Amounts.Select(a => new TemplateFieldDefinition(Prefix + a, "text", TemplateFieldClasses.Salary)),
    ];
}
