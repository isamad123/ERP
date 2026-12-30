using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The parameters of a <c>contribution_scheme</c> policy (slice S1.37 Build item 1, rulings Q1 and Q7; FR-HRM-PAY-20, -21, -02). The policy's code is the scheme code of
/// the S1.20d registration rows (<c>hrm.employment_statutory_registrations.scheme</c>); its versions are effective-dated. One mechanism for every scheme (Q1): no scheme
/// has code of its own. Everything the law (or, for a provident fund, the fund's rules) decides is a named parameter with no default, filled in by the pack after a
/// payroll and tax professional validates it (AS-4, R-002, R-239) or by the customer's own version:
/// <list type="bullet">
/// <item><see cref="Purpose"/>: <c>statutory</c> or <c>provident_fund</c> (S1.44b writes the provident fund ledger from the latter's lines);</item>
/// <item><see cref="Provincial"/>: whether keyed tables are read by the <c>region_code</c> of the employee's work location (Build item 3);</item>
/// <item><see cref="Base"/>: <c>components</c> (the lines whose component flags are in an include list, none in the exclude list) or <c>table</c> (a fixed amount from a
/// table of kind <c>ceiling</c> or <c>lookup</c>, such as a wage the law names, optionally pro-rata by paid days);</item>
/// <item><see cref="Ceiling"/>: none, or a table giving the most the base may be (optionally pro-rata by paid days);</item>
/// <item><see cref="Employee"/> and <see cref="Employer"/>: each share's rate table (kind <c>rate</c>), the component its amount goes to, and optionally a limit table
/// (kind <c>rate</c>) the rate may not exceed (a pack check such as a recognised fund's limit, Q4); a share may be <c>none</c>;</item>
/// <item>rounding of each share (<see cref="RoundingUnit"/>, <see cref="RoundingMode"/>, ruling Q7);</item>
/// <item><see cref="RegistrationNumberRequired"/>: whether a registration without a number raises <c>missing_statutory_id</c> (Q8).</item>
/// </list>
/// The optional <c>eligibility</c> parameter (an S1.23 rule) only suggests who should be registered (ruling Q2); it never decides a contribution. No number of any law is
/// in this code.
/// </summary>
public sealed record ContributionScheme(
    string Purpose,
    bool Provincial,
    ContributionBase Base,
    ContributionCeiling Ceiling,
    ContributionShare Employee,
    ContributionShare Employer,
    decimal RoundingUnit,
    string RoundingMode,
    bool RegistrationNumberRequired)
{
    /// <summary>
    /// G7 (R-3767, R-441): how a pay difference of an earlier month counts in the base: <see cref="ContributionSchemePolicy.ArrearsThisMonth"/> (in the month it is paid, under that month's ceiling) or
    /// <see cref="ContributionSchemePolicy.ArrearsNotCounted"/>; null: the scheme does not say, and the person is not calculated. Left out of a snapshot while it says nothing.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Arrears { get; init; }

    /// <summary>Every table code the scheme names, in ordinal order.</summary>
    public IReadOnlyList<string> TableCodes() =>
    [
        .. new[] { Base.Table, Ceiling.Table, Employee.RateTable, Employee.LimitTable, Employer.RateTable, Employer.LimitTable }
            .Where(c => c is not null).Select(c => c!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
    ];

    /// <summary>The component codes the scheme's shares go to.</summary>
    public IEnumerable<string> Components() => new[] { Employee.Component, Employer.Component }.Where(c => c is not null).Select(c => c!);
}

/// <summary>The base of a scheme: method <c>components</c> with its flag lists, or <c>table</c> with the table and its pro-rata (<c>none</c> or <c>paid_days</c>).</summary>
public sealed record ContributionBase(string Method, IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, string? Table, string? ProRata);

/// <summary>The ceiling of a scheme's base: method <c>none</c>, or <c>table</c> with the table and its pro-rata.</summary>
public sealed record ContributionCeiling(string Method, string? Table, string? ProRata);

/// <summary>One share of a scheme: method <c>none</c>, or <c>rate</c> with its rate table, the component it goes to and an optional limit table.</summary>
public sealed record ContributionShare(string Method, string? RateTable, string? Component, string? LimitTable)
{
    public bool IsPaid => Method == ContributionSchemePolicy.Rate;
}

/// <summary>Reading and checking the <c>contribution_scheme</c> parameters (the JSON schema is in <c>policy-types.json</c>; this adds what it cannot say).</summary>
public static class ContributionSchemePolicy
{
    public const string PolicyType = "contribution_scheme";

    public const string Statutory = "statutory";
    public const string ProvidentFund = "provident_fund";
    public const string Components = "components";
    public const string Table = "table";
    public const string None = "none";
    public const string Rate = "rate";
    public const string PaidDays = "paid_days";
    public const string ArrearsThisMonth = "this_month";
    public const string ArrearsNotCounted = "not_counted";

    private const string K = "errors.hrm.pay.contribution.scheme.";
    public const string BaseFields = K + "base_fields";
    public const string CeilingFields = K + "ceiling_fields";
    public const string ShareFields = K + "share_fields";
    public const string NoShare = K + "no_share";
    public const string SameComponent = K + "same_component";
    public const string FlagInTwoLists = K + "flag_in_two_lists";
    public const string RoundingUnitNotPositive = K + "rounding_unit_not_positive";

    /// <summary>Every key <see cref="Check"/> answers with besides the S1.23 rule keys of the eligibility (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> CheckKeys { get; } = [BaseFields, CeilingFields, ShareFields, NoShare, SameComponent, FlagInTwoLists, RoundingUnitNotPositive];

    private static readonly string[] Shares = ["employee", "employer"];

    /// <summary>The scheme of a parameter object that passed the schema and <see cref="Check"/>.</summary>
    public static ContributionScheme Read(JsonElement p)
    {
        static IReadOnlyList<string> List(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : [];
        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static ContributionShare Share(JsonElement s) => new(s.GetProperty("method").GetString()!, Text(s, "rateTable"), Text(s, "component"), Text(s, "limitTable"));

        var b = p.GetProperty("base");
        var c = p.GetProperty("ceiling");
        var r = p.GetProperty("rounding");
        return new ContributionScheme(
            p.GetProperty("purpose").GetString()!,
            p.GetProperty("provincial").GetBoolean(),
            new ContributionBase(b.GetProperty("method").GetString()!, List(b, "include"), List(b, "exclude"), Text(b, "table"), Text(b, "proRata")),
            new ContributionCeiling(c.GetProperty("method").GetString()!, Text(c, "table"), Text(c, "proRata")),
            Share(p.GetProperty("employee")),
            Share(p.GetProperty("employer")),
            r.GetProperty("unit").GetDecimal(),
            r.GetProperty("mode").GetString()!,
            p.GetProperty("registrationNumberRequired").GetBoolean()) { Arrears = Text(b, "arrears") };
    }

    /// <summary>The eligibility rule that suggests registration (ruling Q2), or null when the scheme has none.</summary>
    public static PolicyRule? Eligibility(JsonElement p) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("eligibility", out var e) && e.ValueKind == JsonValueKind.Object
            ? PolicyRules.Parse(e, PolicyRules.Attributes).Rule
            : null;

    /// <summary>
    /// What the schema cannot say: each method's fields (and only those), at least one share, two different components, a flag in one base list only, a positive
    /// rounding unit, an eligibility rule in the S1.23 rule language.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        static bool Has(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;
        static string? Method(JsonElement o) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        void Fields(JsonElement o, string where, string key, string[] needed, string[] allowedExtra, string[] all)
        {
            foreach (var name in all)
            {
                var wanted = needed.Contains(name, StringComparer.Ordinal);
                if (wanted && !Has(o, name))
                {
                    errors[where + "." + name] = [key];
                }
                else if (!wanted && !allowedExtra.Contains(name, StringComparer.Ordinal) && o.TryGetProperty(name, out _))
                {
                    errors[where + "." + name] = [key];
                }
            }
        }

        if (p.TryGetProperty("base", out var b) && Method(b) is { } bm)
        {
            string[] all = ["include", "exclude", "table", "proRata", "arrears"];
            if (bm == Components)
            {
                Fields(b, "base", BaseFields, ["include"], ["exclude", "arrears"], all);
                var include = b.TryGetProperty("include", out var i) && i.ValueKind == JsonValueKind.Array ? i.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];
                var exclude = b.TryGetProperty("exclude", out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray().Where(y => y.ValueKind == JsonValueKind.String).Select(y => y.GetString()!).ToList() : [];
                if (include.Intersect(exclude, StringComparer.Ordinal).Any() || include.Distinct().Count() != include.Count || exclude.Distinct().Count() != exclude.Count)
                {
                    errors["base.include"] = [FlagInTwoLists];
                }
            }
            else
            {
                Fields(b, "base", BaseFields, ["table", "proRata"], [], all);
            }
        }

        if (p.TryGetProperty("ceiling", out var c) && Method(c) is { } cm)
        {
            Fields(c, "ceiling", CeilingFields, cm == Table ? ["table", "proRata"] : [], [], ["table", "proRata"]);
        }

        var paid = new List<string>();
        var components = new List<(string Share, string Code)>();
        foreach (var share in Shares)
        {
            if (p.TryGetProperty(share, out var s) && Method(s) is { } sm)
            {
                if (sm == Rate)
                {
                    paid.Add(share);
                    Fields(s, share, ShareFields, ["rateTable", "component"], ["limitTable"], ["rateTable", "component", "limitTable"]);
                    if (s.TryGetProperty("component", out var code) && code.ValueKind == JsonValueKind.String)
                    {
                        components.Add((share, code.GetString()!));
                    }
                }
                else
                {
                    Fields(s, share, ShareFields, [], [], ["rateTable", "component", "limitTable"]);
                }
            }
        }

        if (paid.Count == 0 && Shares.All(s => p.TryGetProperty(s, out var o) && Method(o) is not null))
        {
            errors["employee.method"] = [NoShare];
        }

        if (components.Count == 2 && string.Equals(components[0].Code, components[1].Code, StringComparison.OrdinalIgnoreCase))
        {
            errors["employer.component"] = [SameComponent];
        }

        if (p.TryGetProperty("rounding", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.Number && unit.GetDecimal() <= 0m)
        {
            errors["rounding.unit"] = [RoundingUnitNotPositive];
        }

        if (p.TryGetProperty("eligibility", out var e))
        {
            var (_, problem) = PolicyRules.Parse(e, PolicyRules.Attributes);
            if (problem is not null)
            {
                errors["eligibility"] = [problem];
            }
        }

        return errors;
    }
}

/// <summary>The <c>contribution_scheme</c> check beyond the schema, registered beside the HR policy types.</summary>
public sealed class ContributionSchemeCheck : IPolicyParameterCheck
{
    public string PolicyType => ContributionSchemePolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => ContributionSchemePolicy.Check(parameters);
}

/// <summary>
/// One scheme as the calculator froze it for one employee (FR-HRM-PAY-31): the scheme code, the policy version, the parameters (null when they could not be read), the
/// employee's registration on the day (<c>applicable</c>, <c>exempt</c> or <c>none</c>, with the exemption reason), the tables it names in the version in force (the
/// company's own before the tenant-wide one), and a problem found while freezing. Ids, codes and amounts only.
/// </summary>
public sealed record ContributionFrozenScheme(
    string Code,
    Guid? PolicyVersionId,
    ContributionScheme? Scheme,
    string Registration,
    string? ExemptionReason,
    IReadOnlyList<SnapshotTable> Tables,
    string? Problem,
    string? ProblemDetail)
{
    public const string Applicable = "applicable";
    public const string Exempt = "exempt";
    public const string NotRegistered = "none";
}

/// <summary>
/// What the contribution calculator froze for one employee: the day it read (the period's end, or the last day employed in the period when earlier; ruling Q3), the work
/// location of the assignment in force that day and its <c>region_code</c> (null when the assignment names no location), and every scheme of the company in force that day.
/// </summary>
public sealed record ContributionFrozen(DateOnly AsOf, Guid? LocationId, string? Region, IReadOnlyList<ContributionFrozenScheme> Schemes);

/// <summary>The answer of <see cref="ContributionCalculation.Calculate"/>: the amount (null with a problem), the base and rate behind it, the scheme and share, and the steps.</summary>
public sealed record ContributionOutcome(decimal? Amount, string? Problem, IReadOnlyList<string> Steps, decimal? Base, decimal? Rate, string? Scheme, string? Share);

/// <summary>
/// One share of one contribution scheme for one employee and period (slice S1.37 Build items 1, 3 and 4; FR-HRM-PAY-20, -21), a pure function of the frozen data, the
/// component asked for, the lines worked out before it and the named inputs. Decimal throughout, no clock, no number of any law:
/// <list type="number">
/// <item>the scheme whose employee or employer share goes to the component (none defined: incomplete, never zero; two applicable: incomplete);</item>
/// <item>the employee's registration decides (ruling Q2): exempt or not registered gives nothing, with the reason in the trace;</item>
/// <item>a provincial scheme needs the region of the work location (none: incomplete);</item>
/// <item>the base: components (earnings and reimbursements added, deductions taken off, employer contributions and informational lines never counted, never below
/// zero) or the table's amount
/// (pro-rata: times paid days over the period's calendar days);</item>
/// <item>the ceiling, when the scheme has one: the base is at most the table's amount (pro-rata likewise);</item>
/// <item>the share's rate (a keyed table by the region), checked against its limit table when there is one;</item>
/// <item>the amount: base times rate, rounded by the scheme's unit and mode.</item>
/// </list>
/// A keyed table is read by the region (a row per <c>region_code</c>); a table without keyed rows has one unkeyed row.
/// </summary>
public static class ContributionCalculation
{
    /// <summary>The flag of the components this calculator works out (the pack sets it beside <c>statutory</c>).</summary>
    public const string ContributionFlag = "contribution";

    private const string P = "errors.hrm.pay.contribution.";
    public const string NotFrozen = P + "not_frozen";
    public const string NoScheme = P + "no_scheme";
    public const string SchemeInvalid = P + "scheme_invalid";
    public const string ComponentShared = P + "component_shared";
    public const string ComponentKind = P + "component_kind";
    public const string NoRegion = P + "no_region";
    public const string TableMissing = P + "table_missing";
    public const string TableKind = P + "table_kind";
    public const string TableRowMissing = P + "table_row_missing";
    public const string TableKeyed = P + "table_keyed";
    public const string TableCurrency = P + "table_currency";
    public const string RateAboveLimit = P + "rate_above_limit";

    /// <summary>
    /// S1.39a (R-441, AS-4): an arrears line (a retroactive difference of an earlier period) would count in this month's base. Whether arrears count in the base of the
    /// month paid, of the month earned, or not at all (and under which month's ceiling) is the law's choice; until the payroll and tax professional gives it as scheme
    /// data the employee is incomplete, never guessed.
    /// </summary>
    public const string ArrearsInBase = P + "arrears_in_base";

    /// <summary>
    /// S1.39b (AS-4): an off-cycle payment (a bonus, advance or correction run that pays no period) would count in the scheme's base. How such a payment counts against
    /// the month's base and ceiling is the law's choice; the employee is incomplete until the professional gives it as scheme data (R-446). Pay it with the regular run.
    /// </summary>
    public const string OffCycleBase = P + "off_cycle_base";

    /// <summary>Every problem key of the contribution calculator (kept in step with the localization files by a unit test).</summary>
    public const string RunRequired = P + "run_required";
    public const string CompanyRequired = P + "company_required";

    /// <summary>Every problem key of the contribution calculator and its endpoints (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } =
        [RunRequired, CompanyRequired, NotFrozen, NoScheme, SchemeInvalid, ComponentShared, ComponentKind, NoRegion, TableMissing, TableKind, TableRowMissing, TableKeyed, TableCurrency, RateAboveLimit, ArrearsInBase, OffCycleBase];

    public const string EmployeeShare = "employee";
    public const string EmployerShare = "employer";

    /// <param name="f">The frozen data of the employee.</param>
    /// <param name="component">The component worked out.</param>
    /// <param name="lines">The lines worked out before it.</param>
    /// <param name="inputs">The named inputs.</param>
    /// <param name="offCycle">S1.39b: the employee is paid only an off-cycle run's own inputs: a base of components that stays zero gives zero, any other base is refused
    /// (<see cref="OffCycleBase"/>); a table base is the period's and is never taken again (zero).</param>
    public static ContributionOutcome Calculate(ContributionFrozen? f, StatutoryComponent component, IReadOnlyList<StatutoryLine> lines, IReadOnlyDictionary<string, decimal> inputs, bool offCycle = false)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(inputs);
        var steps = new List<string>();
        string? problemKey = null;
        if (f is null)
        {
            return Fail(NotFrozen, "no contribution data was frozen for this employee", null, null);
        }

        // 1. The scheme whose share goes to this component (by the component's code; codes are unique in a company).
        bool Pays(ContributionFrozenScheme s) => s.Scheme is { } x && x.Components().Contains(component.Code, StringComparer.OrdinalIgnoreCase);
        var paying = f.Schemes.Where(Pays).ToList();
        if (paying.Count == 0)
        {
            var unreadable = f.Schemes.Where(s => s.Scheme is null).Select(s => s.Code).ToList();
            return unreadable.Count > 0
                ? Fail(SchemeInvalid, Invariant($"no readable scheme sends a share to {component.Code}; unreadable: {string.Join(", ", unreadable)}"), null, null)
                : Fail(NoScheme, Invariant($"no contribution scheme in force on {f.AsOf:yyyy-MM-dd} sends a share to {component.Code}"), null, null);
        }

        // 2. The registration decides (ruling Q2).
        var applicable = paying.Where(s => s.Registration == ContributionFrozenScheme.Applicable).ToList();
        if (applicable.Count > 1)
        {
            return Fail(ComponentShared, Invariant($"{component.Code} receives a share of {string.Join(", ", applicable.Select(s => s.Code))}"), null, null);
        }

        if (applicable.Count == 0)
        {
            foreach (var s in paying)
            {
                steps.Add(s.Registration == ContributionFrozenScheme.Exempt
                    ? Invariant($"scheme {s.Code}: does not apply on {f.AsOf:yyyy-MM-dd} (exempt: {s.ExemptionReason}): 0")
                    : Invariant($"scheme {s.Code}: no registration on {f.AsOf:yyyy-MM-dd}: 0"));
            }

            return new ContributionOutcome(0m, null, steps, null, null, paying[0].Code, null);
        }

        var frozen = applicable[0];
        if (frozen.Problem is { } frozenProblem)
        {
            return Fail(frozenProblem, frozen.ProblemDetail, frozen.Code, null);
        }

        var scheme = frozen.Scheme!;
        var shareName = string.Equals(scheme.Employee.Component, component.Code, StringComparison.OrdinalIgnoreCase) && scheme.Employee.IsPaid ? EmployeeShare : EmployerShare;
        var share = shareName == EmployeeShare ? scheme.Employee : scheme.Employer;
        var expectedKind = shareName == EmployeeShare ? "deduction" : "employer_contribution";
        steps.Add(Invariant($"scheme {frozen.Code} (policy version {frozen.PolicyVersionId}, {scheme.Purpose}), {shareName} share, registration applicable on {f.AsOf:yyyy-MM-dd}"));
        if (component.Kind != expectedKind)
        {
            return Fail(ComponentKind, Invariant($"{component.Code} is of kind {component.Kind}; the {shareName} share needs kind {expectedKind}"), frozen.Code, shareName);
        }

        // 3. The region of the work location (Build item 3, ruling Q3).
        string? region = null;
        if (scheme.Provincial)
        {
            if (f.Region is not { Length: > 0 } r)
            {
                return Fail(NoRegion, Invariant($"the work location on {f.AsOf:yyyy-MM-dd} {(f.LocationId is null ? "is not recorded" : "has no region code")}"), frozen.Code, shareName);
            }

            region = r;
            steps.Add(Invariant($"region {region} (location {f.LocationId} on {f.AsOf:yyyy-MM-dd})"));
        }

        var tables = frozen.Tables.ToDictionary(t => t.Code, StringComparer.Ordinal);

        // 4. The base.
        decimal @base;
        if (scheme.Base.Method == ContributionSchemePolicy.Components)
        {
            var parts = new List<string>();
            @base = 0m;
            foreach (var line in lines)
            {
                var flags = line.Flags.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
                if (!scheme.Base.Include.Any(flags.Contains) || scheme.Base.Exclude.Any(flags.Contains) || line.Kind is not ("earning" or "reimbursement" or "deduction"))
                {
                    continue;
                }

                if (line.PeriodStart is { } past && scheme.Arrears == ContributionSchemePolicy.ArrearsNotCounted)
                {
                    steps.Add(Invariant($"{line.Code} {line.Amount} is a difference of the period from {past:yyyy-MM-dd}: not counted in the base"));
                    continue;
                }

                if (line.PeriodStart is { } earlier && scheme.Arrears != ContributionSchemePolicy.ArrearsThisMonth)
                {
                    return Fail(ArrearsInBase, Invariant($"{line.Code} {line.Amount} is arrears of the period from {earlier:yyyy-MM-dd}; the scheme does not say how arrears count in its base (R-441)"), frozen.Code, shareName);
                }

                var sign = line.Kind == "deduction" ? -1m : 1m;
                @base += sign * line.Amount;
                parts.Add(Invariant($"{(sign > 0 ? "+" : "-")} {line.Code} {line.Amount}{(line.PeriodStart is { } of ? Invariant($" (difference of the period from {of:yyyy-MM-dd})") : "")}"));
            }

            steps.Add(Invariant($"base from components flagged {string.Join(", ", scheme.Base.Include)}: {(parts.Count == 0 ? "none" : string.Join(" ", parts))} = {@base}"));
            if (offCycle && @base != 0m)
            {
                return Fail(OffCycleBase, Invariant($"an off-cycle payment of {@base} would count in the base; the scheme does not say how it counts against the month's base and ceiling (R-446)"), frozen.Code, shareName);
            }
            if (@base < 0m)
            {
                steps.Add(Invariant($"base below zero ({@base}): 0"));
                @base = 0m;
            }
        }
        else if (offCycle)
        {
            steps.Add("off-cycle: a base from a table is the period's, taken by the regular run: 0");
            return new ContributionOutcome(0m, null, steps, null, null, frozen.Code, shareName);
        }
        else
        {
            if (Amount(scheme.Base.Table!, region) is not { } fixedBase)
            {
                return Done(frozen.Code, shareName);
            }

            @base = ProRata(fixedBase, scheme.Base.ProRata!, "base");
        }

        // 5. The ceiling.
        if (scheme.Ceiling.Method == ContributionSchemePolicy.Table)
        {
            if (Amount(scheme.Ceiling.Table!, region) is not { } ceilingAmount)
            {
                return Done(frozen.Code, shareName);
            }

            var ceiling = ProRata(ceilingAmount, scheme.Ceiling.ProRata!, "ceiling");
            if (@base > ceiling)
            {
                steps.Add(Invariant($"base {@base} above the ceiling {ceiling}: {ceiling}"));
                @base = ceiling;
            }
            else
            {
                steps.Add(Invariant($"base {@base} within the ceiling {ceiling}"));
            }
        }

        // 6. The rate and its limit.
        if (RateOf(share.RateTable!, region) is not { } rate)
        {
            return Done(frozen.Code, shareName);
        }

        if (share.LimitTable is { } limitTable)
        {
            if (RateOf(limitTable, region) is not { } limit)
            {
                return Done(frozen.Code, shareName);
            }

            if (rate > limit)
            {
                return Fail(RateAboveLimit, Invariant($"rate {rate} above the limit {limit}"), frozen.Code, shareName);
            }

            steps.Add(Invariant($"rate {rate} within the limit {limit}"));
        }

        // 7. The amount.
        var exact = PayRounding.Internal(@base * rate);
        var amount = TaxCalculation.Round(exact, scheme.RoundingUnit, scheme.RoundingMode);
        steps.Add(Invariant($"{shareName} share: {@base} x {rate} = {exact}"));
        if (amount != exact)
        {
            steps.Add(Invariant($"rounding to {scheme.RoundingUnit} ({scheme.RoundingMode}): {exact} to {amount}"));
        }

        return new ContributionOutcome(amount, null, steps, @base, rate, frozen.Code, shareName);

        ContributionOutcome Fail(string problem, string? detail, string? code, string? shareOf)
        {
            steps.Add(detail is null ? problem : problem + ": " + detail);
            return new ContributionOutcome(null, problem, steps, null, null, code, shareOf);
        }

        ContributionOutcome Done(string code, string shareOf) => new(null, problemKey ?? TableMissing, steps, null, null, code, shareOf);

        decimal ProRata(decimal value, string how, string what)
        {
            if (how != ContributionSchemePolicy.PaidDays)
            {
                return value;
            }

            var paid = inputs.GetValueOrDefault(PayInputNames.PaidDays);
            var days = inputs.GetValueOrDefault(PayInputNames.PeriodDays);
            var result = days <= 0m ? 0m : PayRounding.Internal(value * paid / days);
            steps.Add(Invariant($"{what} pro-rata by paid days: {value} x {paid} / {days} = {result}"));
            return result;
        }

        decimal? Amount(string code, string? key) => Lookup(code, key, false);

        decimal? RateOf(string code, string? key) => Lookup(code, key, true);

        decimal? Lookup(string code, string? key, bool rate)
        {
            if (!tables.TryGetValue(code, out var table))
            {
                problemKey = TableMissing;
                steps.Add(Invariant($"table {code} has no version in force on {f.AsOf:yyyy-MM-dd}"));
                return null;
            }

            var (value, text, problem) = ContributionTables.At(table, key, rate);
            steps.Add(text);
            problemKey = problem;
            return value;
        }
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Values of the statutory tables a contribution scheme names (slice S1.37 Build items 1 and 3): an amount (kinds <c>ceiling</c>, <c>lookup</c>) or a rate (kind <c>rate</c>), by region.</summary>
public static class ContributionTables
{
    public const string Lookup = "lookup";

    /// <summary>
    /// A table with keyed rows is read by the key (the region code): exactly one row with that key; no key (a scheme that is not provincial) is refused. A table without
    /// keyed rows has exactly one unkeyed row. The value is the row's fixed amount (amount) or its rate (rate). Every value names the table, its version and the row.
    /// </summary>
    public static (decimal? Value, string Text, string? Problem) At(SnapshotTable table, string? key, bool rate)
    {
        ArgumentNullException.ThrowIfNull(table);
        var head = Invariant($"{table.Code} (version {table.TableId} from {table.ValidFrom:yyyy-MM-dd})");
        string[] kinds = rate ? [StatutoryTableValues.Rate] : [StatutoryTableValues.Ceiling, Lookup];
        if (!kinds.Contains(table.Kind))
        {
            return (null, Invariant($"{head}: kind {table.Kind}, expected {string.Join(" or ", kinds)}"), ContributionCalculation.TableKind);
        }

        var keyed = table.Rows.Where(r => r.Key is not null).ToList();
        List<SnapshotTableRow> rows;
        if (keyed.Count > 0)
        {
            if (key is null)
            {
                return (null, Invariant($"{head}: rows are keyed by region, the scheme is not provincial"), ContributionCalculation.TableKeyed);
            }

            rows = [.. keyed.Where(r => string.Equals(r.Key, key, StringComparison.Ordinal))];
        }
        else
        {
            rows = [.. table.Rows];
        }

        var what = rate ? "rate" : "fixed amount";
        if (rows.Count != 1 || (rate ? rows[0].Rate : rows[0].FixedAmount) is not { } value)
        {
            return (null, Invariant($"{head}: needs exactly one row with a {what}{(key is null || keyed.Count == 0 ? "" : " for region " + key)}"), ContributionCalculation.TableRowMissing);
        }

        return (value, Invariant($"{head} row {rows[0].Seq}{(rows[0].Key is { } k ? " [" + k + "]" : "")}: {what} {value}"), null);
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
