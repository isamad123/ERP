using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The parameters of a <c>gratuity</c> policy (slice S1.37 Build item 7, ruling Q5; FR-HRM-PAY-26, FR-HRM-CMP-04, -07). The policy reaches a person through the S1.23
/// assignments (pack default, customer override). Everything the law (or the employer's own scheme) decides is a named parameter with no default, filled in by the pack
/// after a payroll and tax professional validates it (AS-4, R-002, R-239) or by the customer's own version:
/// <list type="bullet">
/// <item><see cref="Entitlement"/>: <c>none</c> (the policy grants no gratuity: a recorded "no scheme", never a silent zero) or <c>service</c> with the minimum service in
/// months, the separation kinds that earn nothing, and an optional S1.23 attribute rule the person must meet;</item>
/// <item><see cref="Service"/>: how a part of a year counts: <c>whole_years</c>, <c>threshold</c> (a part year of at least, or more than, so many months counts as a whole
/// year) or <c>months_fraction</c> (completed months as twelfths);</item>
/// <item><see cref="Wage"/>: the wage per period: <c>compensation</c> (the fixed amounts of the compensation in force on the last day of service, "last drawn" rate) or
/// <c>results</c> (the average of the last N final payroll results up to that day), from the components whose flags are in the include list and none in the exclude
/// list (earnings and reimbursements added, deductions taken off, never below zero); for <c>results</c>, what fewer than N results mean;</item>
/// <item><see cref="Amount"/>: <c>formula</c> (the amount per counted year, in the S1.35 formula grammar over <c>$wage</c>, <c>$counted_years</c>,
/// <c>$service_years</c> and <c>$service_months</c>, times the counted years) or <c>table</c> (a statutory table of kind <c>slab</c> over the counted years giving
/// the number of wages, times the wage);</item>
/// <item><see cref="Cap"/>: <c>none</c>, or a table of kind <c>ceiling</c> giving the most the amount may be;</item>
/// <item>rounding of the amount (<see cref="RoundingUnit"/>, <see cref="RoundingMode"/>).</item>
/// </list>
/// No number of any law is in this code.
/// </summary>
public sealed record GratuityRule(
    GratuityEntitlement Entitlement,
    GratuityService? Service,
    GratuityWage? Wage,
    GratuityAmountRule? Amount,
    GratuityCap? Cap,
    decimal? RoundingUnit,
    string? RoundingMode)
{
    /// <summary>Every table code the policy names, in ordinal order.</summary>
    public IReadOnlyList<string> TableCodes() =>
    [
        .. new[] { Amount?.Table, Cap?.Table }.Where(c => c is not null).Select(c => c!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
    ];
}

/// <summary>Who has earned a gratuity: method <c>none</c> or <c>service</c> with its minimum, the excluded separation kinds and whether an attribute rule is set.</summary>
public sealed record GratuityEntitlement(string Method, int? MinimumServiceMonths, IReadOnlyList<string> ExcludedSeparationKinds, bool HasRule)
{
    /// <summary>G7 (R-3765, R-424 (6)): the codes of the customer's list of exit reasons that earn nothing, for example dismissal for misconduct; empty when the policy names none.</summary>
    public IReadOnlyList<string> ExcludedExitReasons { get; init; } = [];
}

/// <summary>How a part year counts: <c>whole_years</c>, <c>threshold</c> (with its months and comparison <c>at_least</c> or <c>more_than</c>) or <c>months_fraction</c>.</summary>
public sealed record GratuityService(string PartYear, int? ThresholdMonths, string? Comparison)
{
    /// <summary>
    /// S1.54c G7 (CR-126 S1.54c detail f): the periods covered by an employer fund that earn no gratuity: the days on which an applicable statutory registration of
    /// one of these schemes (by code, or by the purpose of the company's <c>contribution_scheme</c> policy of that code) covers the person. Null: every day counts.
    /// </summary>
    public GratuityFundExclusion? ExcludeFundPeriods { get; init; }
}

/// <summary>The schemes (codes) and purposes whose registrations cover periods that earn no gratuity (gap G7); at least one list is not empty.</summary>
public sealed record GratuityFundExclusion(IReadOnlyList<string> Schemes, IReadOnlyList<string> Purposes);

/// <summary>A span a registration covered (gap G7), as frozen: the scheme and its first day, and the day after its last (null: still running).</summary>
public sealed record GratuityCover(string Scheme, DateOnly From, DateOnly? To);

/// <summary>The wage: source <c>compensation</c> or <c>results</c>, the flag lists, and for results the number of periods and what a shorter history means.</summary>
public sealed record GratuityWage(string Source, IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, int? Periods, string? ShortHistory);

/// <summary>The amount: method <c>formula</c> (per counted year) or <c>table</c> (a slab table of wages by counted years).</summary>
public sealed record GratuityAmountRule(string Method, string? Formula, string? Table);

/// <summary>The cap of the amount: method <c>none</c>, or <c>table</c> (kind <c>ceiling</c>).</summary>
public sealed record GratuityCap(string Method, string? Table);

/// <summary>Reading and checking the <c>gratuity</c> parameters (the JSON schema is in <c>policy-types.json</c>; this adds what it cannot say).</summary>
public static class GratuityPolicy
{
    public const string PolicyType = "gratuity";

    public const string None = "none";
    public const string ServiceMethod = "service";
    public const string WholeYears = "whole_years";
    public const string Threshold = "threshold";
    public const string MonthsFraction = "months_fraction";
    public const string AtLeast = "at_least";
    public const string MoreThan = "more_than";
    public const string Compensation = "compensation";
    public const string Results = "results";

    /// <summary>S1.54c G6 (CR-126 S1.54c detail e): the highest period wage of the last N final regular results (piece-rate workers, for example).</summary>
    public const string HighestOfLastN = "highest_of_last_n";
    public const string AverageAvailable = "average_available";
    public const string IncompleteHistory = "incomplete";
    public const string Formula = "formula";
    public const string Table = "table";

    /// <summary>The named inputs a gratuity formula may use (without the dollar sign).</summary>
    public const string WageInput = "wage";
    public const string CountedYearsInput = "counted_years";
    public const string ServiceYearsInput = "service_years";
    public const string ServiceMonthsInput = "service_months";

    public static IReadOnlyList<string> FormulaInputs { get; } = [WageInput, CountedYearsInput, ServiceYearsInput, ServiceMonthsInput];

    private const string K = "errors.hrm.pay.gratuity.policy.";
    public const string Fields = K + "fields";
    public const string FlagInTwoLists = K + "flag_in_two_lists";
    public const string FormulaNames = K + "formula_names";
    public const string RoundingUnitNotPositive = K + "rounding_unit_not_positive";
    public const string FundPeriods = K + "fund_periods";

    /// <summary>Every key <see cref="Check"/> answers with besides the S1.23 rule keys and the formula keys (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> CheckKeys { get; } = [Fields, FlagInTwoLists, FormulaNames, RoundingUnitNotPositive, FundPeriods];

    private static readonly string[] Sections = ["service", "wage", "amount", "cap", "rounding"];

    /// <summary>The policy of a parameter object that passed the schema and <see cref="Check"/>.</summary>
    public static GratuityRule Read(JsonElement p)
    {
        static IReadOnlyList<string> List(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : [];
        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Int(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        var e = p.GetProperty("entitlement");
        var entitlement = new GratuityEntitlement(e.GetProperty("method").GetString()!, Int(e, "minimumServiceMonths"), List(e, "excludedSeparationKinds"),
            e.TryGetProperty("rule", out var rule) && rule.ValueKind == JsonValueKind.Object) { ExcludedExitReasons = List(e, "excludedExitReasons") };
        if (entitlement.Method == None)
        {
            return new GratuityRule(entitlement, null, null, null, null, null, null);
        }

        var s = p.GetProperty("service");
        var w = p.GetProperty("wage");
        var a = p.GetProperty("amount");
        var c = p.GetProperty("cap");
        var r = p.GetProperty("rounding");
        return new GratuityRule(
            entitlement,
            new GratuityService(s.GetProperty("partYear").GetString()!, Int(s, "thresholdMonths"), Text(s, "comparison"))
            {
                ExcludeFundPeriods = s.TryGetProperty("excludeFundPeriods", out var fund) && fund.ValueKind == JsonValueKind.Object
                    ? new GratuityFundExclusion(List(fund, "schemes"), List(fund, "purposes"))
                    : null,
            },
            new GratuityWage(w.GetProperty("source").GetString()!, List(w, "include"), List(w, "exclude"), Int(w, "periods"), Text(w, "shortHistory")),
            new GratuityAmountRule(a.GetProperty("method").GetString()!, Text(a, "formula"), Text(a, "table")),
            new GratuityCap(c.GetProperty("method").GetString()!, Text(c, "table")),
            r.GetProperty("unit").GetDecimal(),
            r.GetProperty("mode").GetString()!);
    }

    /// <summary>The entitlement's attribute rule, or null when the policy has none.</summary>
    public static PolicyRule? EntitlementRule(JsonElement p) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("entitlement", out var e) && e.ValueKind == JsonValueKind.Object
        && e.TryGetProperty("rule", out var r) && r.ValueKind == JsonValueKind.Object
            ? PolicyRules.Parse(r, PolicyRules.Attributes).Rule
            : null;

    /// <summary>
    /// What the schema cannot say: for <c>none</c> no other section; for <c>service</c> every section and each method's fields (and only those), a flag in one wage list
    /// only, a formula that parses and names only the gratuity inputs (no component), a positive rounding unit, an entitlement rule in the S1.23 rule language.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("entitlement", out var e) || Method(e, "method") is not { } em)
        {
            return errors;
        }

        static bool Has(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;
        static string? Method(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        void Need(JsonElement o, string where, string[] needed, string[] all)
        {
            foreach (var name in all)
            {
                var wanted = needed.Contains(name, StringComparer.Ordinal);
                if (wanted != Has(o, name) && (wanted || o.TryGetProperty(name, out _)))
                {
                    errors[where + "." + name] = [Fields];
                }
            }
        }

        if (em == None)
        {
            Need(e, "entitlement", [], ["minimumServiceMonths", "excludedSeparationKinds", "excludedExitReasons", "rule"]);
            foreach (var section in Sections.Where(x => p.TryGetProperty(x, out _)))
            {
                errors[section] = [Fields];
            }

            return errors;
        }

        Need(e, "entitlement", ["minimumServiceMonths", "excludedSeparationKinds"], ["minimumServiceMonths", "excludedSeparationKinds"]);
        if (e.TryGetProperty("rule", out var rule))
        {
            var (_, problem) = PolicyRules.Parse(rule, PolicyRules.Attributes);
            if (problem is not null)
            {
                errors["entitlement.rule"] = [problem];
            }
        }

        foreach (var section in Sections.Where(x => !p.TryGetProperty(x, out var v) || v.ValueKind != JsonValueKind.Object))
        {
            errors[section] = [Fields];
        }

        if (p.TryGetProperty("service", out var s) && Method(s, "partYear") is { } part)
        {
            Need(s, "service", part == Threshold ? ["thresholdMonths", "comparison"] : [], ["thresholdMonths", "comparison"]);
        }

        // S1.54c G7: an exclusion names at least one scheme or purpose.
        if (p.TryGetProperty("service", out var sv) && sv.ValueKind == JsonValueKind.Object && sv.TryGetProperty("excludeFundPeriods", out var fund) && fund.ValueKind == JsonValueKind.Object
            && Strings(fund, "schemes").Count == 0 && Strings(fund, "purposes").Count == 0)
        {
            errors["service.excludeFundPeriods"] = [FundPeriods];
        }

        if (p.TryGetProperty("wage", out var w) && Method(w, "source") is { } source)
        {
            Need(w, "wage", source is Results or HighestOfLastN ? ["include", "periods", "shortHistory"] : ["include"], ["include", "periods", "shortHistory"]);
            var include = Strings(w, "include");
            var exclude = Strings(w, "exclude");
            if (include.Intersect(exclude, StringComparer.Ordinal).Any() || include.Distinct().Count() != include.Count || exclude.Distinct().Count() != exclude.Count)
            {
                errors["wage.include"] = [FlagInTwoLists];
            }
        }

        if (p.TryGetProperty("amount", out var a) && Method(a, "method") is { } am)
        {
            Need(a, "amount", am == Formula ? ["formula"] : ["table"], ["formula", "table"]);
            if (am == Formula && Method(a, "formula") is { } formula)
            {
                var (tree, problems) = FormulaLanguage.Parse(formula);
                if (tree is null)
                {
                    errors["amount.formula"] = [.. problems.Select(x => x.ErrorKey).Distinct()];
                }
                else
                {
                    var (components, inputs) = FormulaLanguage.Names(tree);
                    if (components.Count > 0 || inputs.Any(i => !FormulaInputs.Contains(i, StringComparer.Ordinal)))
                    {
                        errors["amount.formula"] = [FormulaNames];
                    }
                }
            }
        }

        if (p.TryGetProperty("cap", out var c) && Method(c, "method") is { } cm)
        {
            Need(c, "cap", cm == Table ? ["table"] : [], ["table"]);
        }

        if (p.TryGetProperty("rounding", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.Number && unit.GetDecimal() <= 0m)
        {
            errors["rounding.unit"] = [RoundingUnitNotPositive];
        }

        return errors;

        static List<string> Strings(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
    }
}

/// <summary>The <c>gratuity</c> check beyond the schema, registered beside the HR policy types.</summary>
public sealed class GratuityCheck : IPolicyParameterCheck
{
    public string PolicyType => GratuityPolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => GratuityPolicy.Check(parameters);
}

/// <summary>
/// One amount of the wage as the calculator froze it: where it comes from (<c>compensation</c> on a date, or the result of a pay period, named by <see cref="Source"/>),
/// the period's end or the date, the component, its kind, the flags of its version on that day and the amount (null: the compensation line has no fixed amount).
/// </summary>
public sealed record GratuityWagePart(string Source, DateOnly On, string Component, string Kind, IReadOnlyList<string> Flags, decimal? Amount);

/// <summary>
/// What the gratuity calculator froze for one person and date (FR-HRM-PAY-31 by analogy: everything the pure calculation reads): the date asked, the service start and
/// the last day of service counted (the date, or the leaving date when earlier), the separation kind (null when the person had not left by the date), the policy (null
/// parameters when they could not be read) and whether its entitlement rule is met (null: no rule), the wage currency and parts, the number of final results found
/// (source <c>results</c>), the tables the policy names in the version in force on the last day of service, and a problem found while freezing.
/// </summary>
public sealed record GratuityFrozen(
    DateOnly AsOf,
    DateOnly ServiceStart,
    DateOnly ServiceEnd,
    string? SeparationKind,
    string? PolicyCode,
    Guid? PolicyVersionId,
    GratuityRule? Rule,
    bool? EntitlementRuleMet,
    string? Currency,
    IReadOnlyList<GratuityWagePart> WageParts,
    int ResultPeriods,
    IReadOnlyList<SnapshotTable> Tables,
    string? Problem,
    string? ProblemDetail)
{
    /// <summary>S1.54c G7: the spans covered by an applicable registration of a scheme the policy excludes (null when the policy excludes none).</summary>
    public IReadOnlyList<GratuityCover>? FundCover { get; init; }

    /// <summary>
    /// G7 (R-3765): what the recorded reason of the leaving means under the policy's excluded exit reasons: <see cref="GratuityExitReason"/>; null when the policy names none or the person has not left.
    /// Never the reason itself: whoever reads a gratuity need not be somebody who may read why a person left.
    /// </summary>
    public string? ExitReason { get; init; }
}

/// <summary>The recorded reason of a leaving against the excluded exit reasons of a gratuity policy (G7, R-3765).</summary>
public static class GratuityExitReason
{
    public const string Excluded = "excluded";
    public const string Earns = "earns";

    /// <summary>A termination without a recorded reason, while the policy excludes reasons: nobody can say whether it earns a gratuity.</summary>
    public const string Missing = "missing";

    public static string? Of(IReadOnlyList<string> excluded, string? separationKind, string? reason)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        return excluded.Count == 0 || separationKind is null ? null
            : reason is { Length: > 0 } ? (excluded.Contains(reason, StringComparer.Ordinal) ? Excluded : Earns)
            : separationKind == Erp.Hrm.Contracts.Separations.SeparationStatuses.Termination ? Missing : Earns;
    }
}

/// <summary>The length of service: completed years, the completed months of the part year, the days left, and the calendar days in all.</summary>
public sealed record ServiceLength(int Years, int Months, int Days, int TotalDays)
{
    public int TotalMonths => (Years * 12) + Months;

    /// <summary>
    /// The service from <paramref name="start"/> to <paramref name="lastDay"/>, both days included: the most whole months from the start that end on or before the day
    /// after the last day, then the days left. A month from a day a shorter month lacks (the 29th to the 31st) ends on that shorter month's last day, so the next
    /// month starts on the first day of the following month (review S1.37b finding 4). Zero when the last day is before the start.
    /// </summary>
    public static ServiceLength Between(DateOnly start, DateOnly lastDay)
    {
        if (lastDay < start)
        {
            return new ServiceLength(0, 0, 0, 0);
        }

        var end = lastDay.AddDays(1);
        var months = ((end.Year - start.Year) * 12) + end.Month - start.Month;
        while (months > 0 && Boundary(start, months) > end)
        {
            months--;
        }

        var days = end.DayNumber - Boundary(start, months).DayNumber;
        return new ServiceLength(months / 12, months % 12, days, end.DayNumber - start.DayNumber);
    }

    /// <summary>The first day after <paramref name="months"/> whole months from the start.</summary>
    private static DateOnly Boundary(DateOnly start, int months)
    {
        var day = start.AddMonths(months);
        return day.Day < start.Day ? day.AddDays(1) : day; // the target month is shorter than the start day: the month ends on its last day
    }
}

/// <summary>The answer of <see cref="GratuityCalculation.Calculate"/>.</summary>
public sealed record GratuityOutcome(
    string Status,
    decimal? Amount,
    string? ReasonKey,
    ServiceLength? Service,
    decimal? CountedYears,
    decimal? Wage,
    IReadOnlyList<string> Steps);

/// <summary>
/// The gratuity of one person on one date (slice S1.37 Build item 7, ruling Q5), a pure function of the frozen data. Decimal throughout, no clock, no number of any law:
/// <list type="number">
/// <item>the policy (none: <c>rule_missing</c>, never zero; unreadable or a freezing problem: <c>incomplete</c>); a policy whose entitlement is <c>none</c> grants
/// nothing (<c>not_entitled</c>, "no gratuity scheme");</item>
/// <item>the service from the service start to the last day counted, both included, in completed years, months and days;</item>
/// <item>entitlement: an excluded separation kind, an entitlement rule not met, or less than the minimum service in completed months: <c>not_entitled</c> with the
/// reason, zero;</item>
/// <item>the counted years: whole years, a part year by the threshold, or completed months as twelfths;</item>
/// <item>the wage: the compensation's fixed amounts, or the average of the last N final results (fewer: the average of those found, or incomplete, as the policy
/// says; none: incomplete), from the flagged components (earnings and reimbursements added, deductions taken off, never below zero);</item>
/// <item>the amount: the formula's amount per counted year times the counted years, or the wage times the slab table's value at the counted years;</item>
/// <item>the cap, then rounding by the policy's unit and mode.</item>
/// </list>
/// </summary>
public static class GratuityCalculation
{
    /// <summary>The flag a pay component's version may carry to say it is a gratuity component (no calculator reads it in a run; S1.43 and S1.44b decide the line).</summary>
    public const string Code = "gratuity";

    private const string P = "errors.hrm.pay.gratuity.";
    public const string NoRule = P + "no_rule";
    public const string RuleInvalid = P + "rule_invalid";
    public const string NoScheme = P + "no_scheme";
    public const string BelowMinimum = P + "below_minimum_service";
    public const string RuleNotMet = P + "rule_not_met";
    public const string SeparationExcluded = P + "separation_kind_excluded";
    public const string ExitReasonExcluded = P + "exit_reason_excluded";
    public const string ExitReasonMissing = P + "exit_reason_missing";
    public const string NoWage = P + "no_wage";
    public const string WageNotFixed = P + "wage_not_fixed";
    public const string WageHistoryShort = P + "wage_history_short";
    public const string FormulaFailed = P + "formula_failed";
    public const string TableMissing = P + "table_missing";
    public const string TableKind = P + "table_kind";
    public const string TableRowMissing = P + "table_row_missing";
    public const string TableCurrency = P + "table_currency";
    /// <summary>S1.75b (R-2066): the results the wage is read from were paid in more than one currency (companies of the same service).</summary>
    public const string WageCurrencies = P + "wage_currencies";
    /// <summary>S1.75b (review M4, R-2183): the salary the wage is read from is agreed in another currency than the pay group pays in; no such amount is converted or used (one text for every reader).</summary>
    public const string WageOtherCurrency = PayPeriodRateRules.WageOtherCurrency;
    public const string VersionUnknown = P + "version_unknown";
    public const string SalaryClass = P + "salary_class_required";
    public const string FundCovered = P + "fund_covered";

    /// <summary>Every reason and problem key of the gratuity calculator and its endpoint (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } =
    [
        NoRule, RuleInvalid, NoScheme, BelowMinimum, RuleNotMet, SeparationExcluded, ExitReasonExcluded, ExitReasonMissing, NoWage, WageNotFixed, WageHistoryShort, FormulaFailed, TableMissing, TableKind,
        TableRowMissing, TableCurrency, WageCurrencies, WageOtherCurrency, VersionUnknown, SalaryClass, FundCovered,
    ];

    public static GratuityOutcome Calculate(GratuityFrozen f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var steps = new List<string>();

        // 1. The policy.
        if (f.PolicyVersionId is null)
        {
            return Out(GratuityAmount.RuleMissing, null, f.Problem ?? NoRule, f.ProblemDetail ?? Invariant($"no gratuity policy applies on {f.AsOf:yyyy-MM-dd}"));
        }

        steps.Add(Invariant($"policy {f.PolicyCode} (version {f.PolicyVersionId}) on {f.ServiceEnd:yyyy-MM-dd}"));
        if (f.Rule is null || f.Problem is not null)
        {
            return Out(GratuityAmount.Incomplete, null, f.Problem ?? RuleInvalid, f.ProblemDetail ?? Invariant($"{f.PolicyCode} version {f.PolicyVersionId}"));
        }

        var rule = f.Rule;
        if (rule.Entitlement.Method == GratuityPolicy.None)
        {
            return Out(GratuityAmount.NotEntitled, 0m, NoScheme, "the policy grants no gratuity: 0");
        }

        // 2. The service.
        var service = ServiceLength.Between(f.ServiceStart, f.ServiceEnd);
        steps.Add(Invariant($"service {f.ServiceStart:yyyy-MM-dd} to {f.ServiceEnd:yyyy-MM-dd} (both included): {service.Years} years {service.Months} months {service.Days} days ({service.TotalDays} days)"));

        // 3. Entitlement.
        if (f.SeparationKind is { } kind && rule.Entitlement.ExcludedSeparationKinds.Contains(kind, StringComparer.Ordinal))
        {
            return Out(GratuityAmount.NotEntitled, 0m, SeparationExcluded, Invariant($"separation kind {kind} earns no gratuity: 0"), service);
        }

        if (f.ExitReason == GratuityExitReason.Excluded)
        {
            return Out(GratuityAmount.NotEntitled, 0m, ExitReasonExcluded, "the recorded reason for leaving is one the policy excludes: 0", service);
        }

        if (f.ExitReason == GratuityExitReason.Missing)
        {
            return Out(GratuityAmount.Incomplete, null, ExitReasonMissing, "the policy excludes reasons for leaving and none is recorded for this termination", service);
        }

        if (f.EntitlementRuleMet is false)
        {
            return Out(GratuityAmount.NotEntitled, 0m, RuleNotMet, "the entitlement rule is not met: 0", service);
        }

        var minimum = rule.Entitlement.MinimumServiceMonths ?? 0;
        if (service.TotalMonths < minimum)
        {
            return Out(GratuityAmount.NotEntitled, 0m, BelowMinimum, Invariant($"{service.TotalMonths} completed months, below the minimum of {minimum}: 0"), service);
        }

        steps.Add(Invariant($"entitled: {service.TotalMonths} completed months, minimum {minimum}{(f.EntitlementRuleMet is true ? ", entitlement rule met" : "")}"));

        // 4. The counted years (S1.54c G7: of the service no employer fund covered).
        var countedService = service;
        if (rule.Service!.ExcludeFundPeriods is { } fund)
        {
            var (uncovered, spans) = Uncovered(f.ServiceStart, f.ServiceEnd, f.FundCover ?? []);
            steps.Add(spans.Count == 0
                ? Invariant($"no period covered by an employer fund ({Names(fund)})")
                : Invariant($"periods covered by an employer fund ({Names(fund)}): {string.Join("; ", spans)}; service counted without them: {uncovered.Years} years {uncovered.Months} months {uncovered.Days} days ({uncovered.TotalDays} days)"));
            if (uncovered.TotalDays == 0)
            {
                return Out(GratuityAmount.NotEntitled, 0m, FundCovered, "every day of service was covered by an employer fund: 0", service);
            }

            countedService = uncovered;
        }

        var counted = Counted(rule.Service!, countedService);
        steps.Add(Invariant($"counted years ({rule.Service!.PartYear}{(rule.Service.PartYear == GratuityPolicy.Threshold ? Invariant($", part year {rule.Service.Comparison} {rule.Service.ThresholdMonths} months") : "")}): {Shown(counted)}"));

        // 5. The wage.
        var (wage, wageProblem, wageDetail) = WageOf(rule.Wage!, f, steps);
        if (wage is null)
        {
            return Out(GratuityAmount.Incomplete, null, wageProblem, wageDetail, service, counted);
        }

        var tables = f.Tables.ToDictionary(t => t.Code, StringComparer.Ordinal);

        // 6. The amount.
        decimal amount;
        if (rule.Amount!.Method == GratuityPolicy.Formula)
        {
            var (tree, _) = FormulaLanguage.Parse(rule.Amount.Formula);
            if (tree is null)
            {
                return Out(GratuityAmount.Incomplete, null, RuleInvalid, "the amount formula does not parse", service, counted, wage);
            }

            var inputs = new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                [GratuityPolicy.WageInput] = wage.Value,
                [GratuityPolicy.CountedYearsInput] = counted,
                [GratuityPolicy.ServiceYearsInput] = service.Years,
                [GratuityPolicy.ServiceMonthsInput] = service.TotalMonths,
            };
            decimal perYear;
            var formulaSteps = new List<string>();
            try
            {
                perYear = FormulaLanguage.Evaluate(tree, code => throw new FormulaEvaluationException(FormulaLanguage.Syntax),
                    name => inputs.TryGetValue(name, out var v) ? v : throw new FormulaEvaluationException(FormulaLanguage.InputUnknown), MidpointRounding.AwayFromZero, formulaSteps);
            }
            catch (FormulaEvaluationException e)
            {
                return Out(GratuityAmount.Incomplete, null, FormulaFailed, Invariant($"{rule.Amount.Formula}: {e.ErrorKey}"), service, counted, wage);
            }

            steps.AddRange(formulaSteps);
            amount = PayRounding.Internal(perYear * counted);
            steps.Add(Invariant($"amount per counted year {rule.Amount.Formula} = {perYear}; x {Shown(counted)} counted years = {amount}"));
        }
        else
        {
            if (!tables.TryGetValue(rule.Amount.Table!, out var table))
            {
                return Out(GratuityAmount.Incomplete, null, TableMissing, Invariant($"table {rule.Amount.Table} has no version in force on {f.ServiceEnd:yyyy-MM-dd}"), service, counted, wage);
            }

            var (multiple, text, problem) = StatutoryTableValues.At(table, counted, StatutoryTableValues.Slab);
            steps.Add(text);
            if (multiple is null)
            {
                return Out(GratuityAmount.Incomplete, null, Map(problem), null, service, counted, wage);
            }

            amount = PayRounding.Internal(wage.Value * multiple.Value);
            steps.Add(Invariant($"amount: wage {wage} x {multiple} = {amount}"));
        }

        if (amount < 0m)
        {
            steps.Add(Invariant($"amount below zero ({amount}): 0"));
            amount = 0m;
        }

        // 7. Rounding, then the cap (a rounded amount never passes the cap: review S1.37b finding 5).
        var rounded = TaxCalculation.Round(amount, rule.RoundingUnit!.Value, rule.RoundingMode!);
        if (rounded != amount)
        {
            steps.Add(Invariant($"rounding to {rule.RoundingUnit} ({rule.RoundingMode}): {amount} to {rounded}"));
        }

        amount = rounded;
        if (rule.Cap!.Method == GratuityPolicy.Table)
        {
            if (!tables.TryGetValue(rule.Cap.Table!, out var table))
            {
                return Out(GratuityAmount.Incomplete, null, TableMissing, Invariant($"table {rule.Cap.Table} has no version in force on {f.ServiceEnd:yyyy-MM-dd}"), service, counted, wage);
            }

            var (cap, text, problem) = StatutoryTableValues.At(table, amount, StatutoryTableValues.Ceiling);
            steps.Add(text);
            if (cap is null)
            {
                return Out(GratuityAmount.Incomplete, null, Map(problem), null, service, counted, wage);
            }

            if (amount > cap)
            {
                steps.Add(Invariant($"amount {amount} above the cap {cap}: {cap}"));
                amount = cap.Value;
            }
            else
            {
                steps.Add(Invariant($"amount {amount} within the cap {cap}"));
            }
        }

        steps.Add(Invariant($"gratuity on {f.AsOf:yyyy-MM-dd}: {amount} {f.Currency}"));
        return new GratuityOutcome(GratuityAmount.Calculated, amount, null, service, Shown(counted), wage, steps);

        GratuityOutcome Out(string status, decimal? value, string? reason, string? detail, ServiceLength? s = null, decimal? years = null, decimal? w = null)
        {
            if (detail is not null)
            {
                steps.Add(reason is null ? detail : reason + ": " + detail);
            }

            return new GratuityOutcome(status, value, reason, s, years is { } y ? Shown(y) : null, w, steps);
        }
    }

    /// <summary>
    /// S1.54c G7 (CR-126 S1.54c detail f): the service from the first to the last day (both included) less the days the cover spans hold (each from its first day to
    /// the day before its end), as the sum of the uncovered spans: each span's completed months and days by <see cref="ServiceLength.Between"/>, months added up, days
    /// added up and never made into months (R-496); the covered spans as trace texts.
    /// </summary>
    public static (ServiceLength Uncovered, IReadOnlyList<string> Covered) Uncovered(DateOnly start, DateOnly last, IReadOnlyList<GratuityCover> cover)
    {
        ArgumentNullException.ThrowIfNull(cover);
        var end = last.AddDays(1);
        var clipped = cover
            .Select(c => (c.Scheme, From: c.From < start ? start : c.From, To: c.To is { } to && to < end ? to : end))
            .Where(c => c.From < c.To)
            .OrderBy(c => c.From).ThenBy(c => c.To).ToList();
        var texts = clipped.Select(c => Invariant($"{c.Scheme} {c.From:yyyy-MM-dd} to {c.To.AddDays(-1):yyyy-MM-dd}")).ToList();
        int months = 0, days = 0, total = 0;
        var at = start;
        foreach (var (_, from, to) in clipped)
        {
            if (from > at)
            {
                Add(at, from.AddDays(-1));
            }

            if (to > at)
            {
                at = to;
            }
        }

        if (at < end)
        {
            Add(at, last);
        }

        return (new ServiceLength(months / 12, months % 12, days, total), texts);

        void Add(DateOnly a, DateOnly b)
        {
            var piece = ServiceLength.Between(a, b);
            months += piece.TotalMonths;
            days += piece.Days;
            total += piece.TotalDays;
        }
    }

    private static string Names(GratuityFundExclusion fund) =>
        string.Join(", ", fund.Schemes.Select(x => "scheme " + x).Concat(fund.Purposes.Select(x => "purpose " + x)));

    /// <summary>The counted years of a service length by the policy's part-year method.</summary>
    public static decimal Counted(GratuityService rule, ServiceLength service)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(service);
        return rule.PartYear switch
        {
            GratuityPolicy.WholeYears => service.Years,
            GratuityPolicy.MonthsFraction => service.Years + (service.Months / 12m), // exact twelfths: rounded only with the amount (review S1.37b finding 2)
            _ => service.Years + (Meets(rule, service) ? 1 : 0),
        };

        static bool Meets(GratuityService rule, ServiceLength s) => rule.Comparison == GratuityPolicy.MoreThan
            ? s.Months > rule.ThresholdMonths || (s.Months == rule.ThresholdMonths && s.Days > 0)
            : s.Months >= rule.ThresholdMonths;
    }

    private static (decimal? Wage, string? Problem, string? Detail) WageOf(GratuityWage rule, GratuityFrozen f, List<string> steps)
    {
        bool Counts(GratuityWagePart part) =>
            rule.Include.Any(part.Flags.Contains) && !rule.Exclude.Any(part.Flags.Contains) && part.Kind is "earning" or "reimbursement" or "deduction";

        var parts = f.WageParts.Where(Counts).ToList();
        if (rule.Source == GratuityPolicy.Compensation)
        {
            if (parts.FirstOrDefault(p => p.Amount is null) is { } open)
            {
                return (null, WageNotFixed, Invariant($"{open.Component} has no fixed amount in the compensation on {open.On:yyyy-MM-dd}"));
            }

            if (parts.Count == 0)
            {
                return (null, NoWage, Invariant($"no compensation component flagged {string.Join(", ", rule.Include)} on {f.ServiceEnd:yyyy-MM-dd}"));
            }

            var total = Sum(parts);
            steps.Add(Invariant($"wage from the compensation on {parts[0].On:yyyy-MM-dd} (components flagged {string.Join(", ", rule.Include)}): {Parts(parts)} = {total}"));
            return (Floor(total), null, null);
        }

        var wanted = rule.Periods ?? 0;
        var highest = rule.Source == GratuityPolicy.HighestOfLastN;
        if (f.ResultPeriods == 0)
        {
            return (null, NoWage, Invariant($"no final payroll result up to {f.ServiceEnd:yyyy-MM-dd}"));
        }

        if (f.ResultPeriods < wanted && rule.ShortHistory == GratuityPolicy.IncompleteHistory)
        {
            return (null, WageHistoryShort, Invariant($"{f.ResultPeriods} final results of the {wanted} the policy averages"));
        }

        if (parts.Count == 0)
        {
            return (null, NoWage, Invariant($"no line of the last {f.ResultPeriods} final results carries a component flagged {string.Join(", ", rule.Include)}")); // never a silent zero (review S1.37b finding 1)
        }

        if (highest)
        {
            // S1.54c G6: each period's wage from its own lines; the highest of them (the latest on a tie).
            var byPeriod = parts.GroupBy(p => p.On).OrderByDescending(g => g.Key)
                .Select(g => (On: g.Key, Label: g.First().Source, Wage: Sum(g))).ToList();
            var best = byPeriod.MaxBy(x => x.Wage);
            steps.Add(Invariant($"wage: the highest of the last {f.ResultPeriods} final results{(f.ResultPeriods < wanted ? Invariant($" (of {wanted}: the highest of those found)") : "")} (components flagged {string.Join(", ", rule.Include)}): {string.Join("; ", byPeriod.OrderBy(x => x.On).Select(x => Invariant($"{x.Label} {x.Wage}")))}: {best.Wage} ({best.Label})"));
            return (Floor(best.Wage), null, null);
        }

        var sum = Sum(parts);
        var average = PayRounding.Internal(sum / f.ResultPeriods);
        steps.Add(Invariant($"wage from the last {f.ResultPeriods} final results{(f.ResultPeriods < wanted ? Invariant($" (of {wanted}: the average of those found)") : "")} (components flagged {string.Join(", ", rule.Include)}): {(parts.Count == 0 ? "none" : Parts(parts))} = {sum} / {f.ResultPeriods} = {average}"));
        return (Floor(average), null, null);

        static decimal Sum(IEnumerable<GratuityWagePart> list) => list.Sum(p => (p.Kind == "deduction" ? -1m : 1m) * p.Amount!.Value);
        static string Parts(IEnumerable<GratuityWagePart> list) =>
            string.Join(" ", list.Select(p => Invariant($"{(p.Kind == "deduction" ? "-" : "+")} {p.Component} {p.Amount} ({p.Source})")));
        decimal Floor(decimal value)
        {
            if (value >= 0m)
            {
                return value;
            }

            steps.Add(Invariant($"wage below zero ({value}): 0"));
            return 0m;
        }
    }

    /// <summary>A counted-years figure as shown (four places); the calculation keeps it exact.</summary>
    private static decimal Shown(decimal value) => PayRounding.Internal(value);

    private static string Map(string? tableProblem) => tableProblem switch
    {
        TaxCalculation.TableKind => TableKind,
        _ => TableRowMissing,
    };

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
