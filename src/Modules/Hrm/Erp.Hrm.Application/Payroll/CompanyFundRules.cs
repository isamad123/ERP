using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Policies;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The parameters of a <c>company_fund</c> policy (slice S1.54 part d, gap G10; CR-126 S1.54d detail b; FR-HRM-PAY-20, -21). A company-level fund (the Workers Welfare
/// Fund, the Workers Profit Participation Fund) is paid by the company on a base its finance enters; it is never an employee deduction. Every value the law decides is a
/// table or a parameter an admin changes (rule of thumb); nothing has a default:
/// <list type="bullet">
/// <item><see cref="BaseKinds"/>: the kinds of base the company's finance may enter (for example accounting profit, total income);</item>
/// <item><see cref="TableDate"/>: which version of each table applies: the one in force on the financial year's first or last day;</item>
/// <item><see cref="RateTable"/> (kind <c>rate</c>): the liability is the rate times the base;</item>
/// <item><see cref="Threshold"/> (optional, a <c>ceiling</c> table): nothing is due when the base is below (or at most) it;</item>
/// <item><see cref="CeilingTable"/> (optional, <c>ceiling</c>): the liability never exceeds it;</item>
/// <item><see cref="AllocationTable"/> (optional, <c>rate</c> keyed by region): the liability shared by region (federal, Sindh, Punjab: a table of shares, not code); the shares add
/// up to one;</item>
/// <item><see cref="Workers"/> (optional): who is eligible: the S1.23 rule (non-managerial, for example), the wage of the year from flagged components of final regular
/// results, a wage limit table (monthly average or annual) and the minimum service in days inside the year;</item>
/// <item><see cref="Distribution"/> (optional, needs workers): the liability paid out to eligible workers equally, by wages or by service days, each share capped by a
/// <c>ceiling</c> table; the rest is reported as undistributed;</item>
/// <item>rounding of every amount (<see cref="RoundingUnit"/>, <see cref="RoundingMode"/>).</item>
/// </list>
/// </summary>
public sealed record CompanyFundPolicy(
    IReadOnlyList<string> BaseKinds,
    string TableDate,
    string RateTable,
    CompanyFundThreshold? Threshold,
    string? CeilingTable,
    string? AllocationTable,
    CompanyFundWorkers? Workers,
    CompanyFundDistribution? Distribution,
    decimal RoundingUnit,
    string RoundingMode)
{
    public const string PolicyType = "company_fund";
    public const string PeriodStart = "period_start";
    public const string PeriodEnd = "period_end";

    /// <summary>Every table the policy names, in ordinal order.</summary>
    public IReadOnlyList<string> TableCodes() =>
    [
        .. new[] { RateTable, Threshold?.Table, CeilingTable, AllocationTable, Workers?.WageLimit?.Table, Distribution?.CapTable }
            .Where(c => c is not null).Select(c => c!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
    ];
}

/// <summary>The threshold: a ceiling table and whether a base <c>below</c> or <c>at_most</c> it owes nothing.</summary>
public sealed record CompanyFundThreshold(string Table, string Comparison);

/// <summary>Who is eligible: an optional S1.23 rule, the wage flags, an optional wage limit and the minimum service in days.</summary>
public sealed record CompanyFundWorkers(JsonElement? Rule, IReadOnlyList<string> WageFlags, CompanyFundWageLimit? WageLimit, int MinimumServiceDays);

/// <summary>The wage limit: a ceiling table compared with the monthly average or the annual wage.</summary>
public sealed record CompanyFundWageLimit(string Table, string Basis);

/// <summary>How the liability is paid out to eligible workers, and an optional cap per worker.</summary>
public sealed record CompanyFundDistribution(string Method, string? CapTable);

/// <summary>One person employed in the year as the fund service read them: service days in the year, the year's wage, the number of periods paid, the region and whether the rule matched.</summary>
public sealed record CompanyFundPerson(Guid EmploymentId, string? Region, int ServiceDays, decimal Wages, int PeriodsPaid, bool RuleMet);

/// <summary>A person's answer: eligible or why not, and their share.</summary>
public sealed record CompanyFundPersonResult(Guid EmploymentId, string? Region, int ServiceDays, decimal Wages, bool Eligible, string? Reason, decimal? Share);

/// <summary>One region's share of the liability.</summary>
public sealed record CompanyFundShare(string Region, decimal Share, decimal Amount);

/// <summary>What the calculation gives: a problem (key and detail) or the figures, always with the steps.</summary>
public sealed record CompanyFundOutcome(
    string? Problem, decimal? Rate, decimal? Liability, IReadOnlyList<CompanyFundShare> Shares, IReadOnlyList<CompanyFundPersonResult> People, decimal? Distributed, decimal? Undistributed,
    IReadOnlyList<string> Steps);

/// <summary>Reading, checking and working out a company fund (S1.54d G10). Decimal throughout, no clock, no number of any law.</summary>
public static class CompanyFundRules
{
    public const string Below = "below";
    public const string AtMost = "at_most";
    public const string MonthlyAverage = "monthly_average";
    public const string Annual = "annual";
    public const string Equal = "equal";
    public const string ByWages = "wages";
    public const string ByServiceDays = "service_days";

    public const string Draft = "draft";
    public const string Approved = "approved";
    public const string Locked = "locked";
    public const string Reversed = "reversed";
    public const string Cancelled = "cancelled";

    public const string ReasonRule = "rule";
    public const string ReasonWageLimit = "wage_limit";
    public const string ReasonService = "service";

    public const string OwnerType = "hrm.company_contributions";
    public const string SourceType = "hrm.company_contributions";
    public const string ExportWorkers = "hrm.company_fund_workers";
    public const string ExportPayable = "hrm.company_fund_payable";

    private const string K = "errors.hrm.pay.fund.";
    public const string TableMissing = K + "table_missing";
    public const string TableKind = K + "table_kind";
    public const string TableRow = K + "table_row";
    public const string AllocationNotWhole = K + "allocation_not_whole";
    public const string NoPolicy = K + "no_policy";
    public const string PolicyInvalid = K + "policy_invalid";
    public const string BaseKindInvalid = K + "base_kind_invalid";
    public const string AmountInvalid = K + "amount_invalid";
    public const string PeriodInvalid = K + "period_invalid";
    public const string SourceRequired = K + "source_required";
    public const string ProofRequired = K + "proof_required";
    public const string ProofUnknown = K + "proof_unknown";
    public const string Exists = K + "exists";
    public const string NotDraft = K + "not_draft";
    public const string NotApproved = K + "not_approved";
    public const string NotLocked = K + "not_locked";
    public const string OwnBase = K + "own_base";
    public const string ReasonRequired = K + "reason_required";
    public const string CurrencyInvalid = K + "currency_invalid";
    public const string CurrencyMismatch = K + "currency_mismatch";
    public const string WorkersHidden = K + "workers_hidden";

    private const string R = "errors.hrm.pay.fund.rule.";
    public const string DistributionNeedsWorkers = R + "distribution_needs_workers";
    public const string BaseKindRepeated = R + "base_kind_repeated";
    public const string RoundingUnitNotPositive = R + "rounding_unit_not_positive";

    /// <summary>Every problem and refusal key (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> Keys { get; } =
        [TableMissing, TableKind, TableRow, AllocationNotWhole, NoPolicy, PolicyInvalid, BaseKindInvalid, AmountInvalid, PeriodInvalid, SourceRequired, ProofRequired, ProofUnknown, Exists,
         NotDraft, NotApproved, NotLocked, OwnBase, ReasonRequired, CurrencyInvalid, CurrencyMismatch, WorkersHidden, DistributionNeedsWorkers, BaseKindRepeated, RoundingUnitNotPositive];

    /// <summary>The check keys besides the S1.23 rule keys of the workers' rule.</summary>
    public static IReadOnlyList<string> CheckKeys { get; } = [DistributionNeedsWorkers, BaseKindRepeated, RoundingUnitNotPositive];

    /// <summary>The policy of a parameter object that passed the schema and <see cref="Check"/>.</summary>
    public static CompanyFundPolicy Read(JsonElement p)
    {
        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        CompanyFundWorkers? workers = null;
        if (p.TryGetProperty("workers", out var w) && w.ValueKind == JsonValueKind.Object)
        {
            workers = new CompanyFundWorkers(
                w.TryGetProperty("rule", out var rule) && rule.ValueKind == JsonValueKind.Object ? rule.Clone() : null,
                [.. w.GetProperty("wageFlags").EnumerateArray().Select(x => x.GetString()!)],
                w.TryGetProperty("wageLimit", out var wl) && wl.ValueKind == JsonValueKind.Object ? new CompanyFundWageLimit(wl.GetProperty("table").GetString()!, wl.GetProperty("basis").GetString()!) : null,
                w.GetProperty("minimumServiceDays").GetInt32());
        }

        var r = p.GetProperty("rounding");
        return new CompanyFundPolicy(
            [.. p.GetProperty("baseKinds").EnumerateArray().Select(x => x.GetString()!)],
            p.GetProperty("tableDate").GetString()!,
            p.GetProperty("rateTable").GetString()!,
            p.TryGetProperty("threshold", out var t) && t.ValueKind == JsonValueKind.Object ? new CompanyFundThreshold(t.GetProperty("table").GetString()!, t.GetProperty("comparison").GetString()!) : null,
            Text(p, "ceilingTable"),
            Text(p, "allocationTable"),
            workers,
            p.TryGetProperty("distribution", out var d) && d.ValueKind == JsonValueKind.Object ? new CompanyFundDistribution(d.GetProperty("method").GetString()!, Text(d, "capTable")) : null,
            r.GetProperty("unit").GetDecimal(),
            r.GetProperty("mode").GetString()!);
    }

    /// <summary>What the schema cannot say: a distribution needs the worker list; each base kind once; a positive rounding unit; the workers' rule in the S1.23 rule language.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        var hasWorkers = p.TryGetProperty("workers", out var w) && w.ValueKind == JsonValueKind.Object;
        if (p.TryGetProperty("distribution", out var d) && d.ValueKind == JsonValueKind.Object && !hasWorkers)
        {
            errors["distribution"] = [DistributionNeedsWorkers];
        }

        if (p.TryGetProperty("baseKinds", out var k) && k.ValueKind == JsonValueKind.Array)
        {
            var kinds = k.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
            if (kinds.Distinct(StringComparer.Ordinal).Count() != kinds.Count)
            {
                errors["baseKinds"] = [BaseKindRepeated];
            }
        }

        if (p.TryGetProperty("rounding", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.Number && unit.GetDecimal() <= 0m)
        {
            errors["rounding.unit"] = [RoundingUnitNotPositive];
        }

        if (hasWorkers && w.TryGetProperty("rule", out var rule) && rule.ValueKind == JsonValueKind.Object)
        {
            var (_, problem) = PolicyRules.Parse(rule, PolicyRules.Attributes);
            if (problem is not null)
            {
                errors["workers.rule"] = [problem];
            }
        }

        return errors;
    }

    /// <summary>
    /// Works out a fund's year (CR-126 S1.54d detail b). Worked example (fictional TEST tables): base 10,000,000 of accounting profit, rate 0.05, no threshold: liability
    /// 500,000; allocation TA 0.6 and TB 0.4: 300,000 and 200,000 (the last share takes the rounding rest); three eligible workers, equal distribution capped at 150,000
    /// each: 150,000 x 3 = 450,000 distributed, 50,000 undistributed.
    /// </summary>
    public static CompanyFundOutcome Calculate(CompanyFundPolicy policy, string fundCode, decimal baseAmount, IReadOnlyDictionary<string, SnapshotTable> tables, IReadOnlyList<CompanyFundPerson> people)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(people);
        var steps = new List<string>();
        string? problem = null;
        CompanyFundOutcome Fail(string key, string detail)
        {
            steps.Add(key + ": " + detail);
            return new CompanyFundOutcome(key, null, null, [], [], null, null, steps);
        }

        decimal? Value(string code, decimal at, string kind)
        {
            if (!tables.TryGetValue(code, out var table))
            {
                problem = TableMissing;
                steps.Add(Invariant($"table {code} has no version in force"));
                return null;
            }

            var (value, text, error) = StatutoryTableValues.At(table, at, kind);
            steps.Add(text);
            if (error is not null)
            {
                problem = error == TaxCalculation.TableKind ? TableKind : TableRow;
            }

            return value;
        }

        decimal Round(decimal v) => TaxCalculation.Round(v, policy.RoundingUnit, policy.RoundingMode);

        steps.Add(Invariant($"fund {fundCode}: base {baseAmount}"));
        if (Value(policy.RateTable, baseAmount, StatutoryTableValues.Rate) is not { } rate)
        {
            return Fail(problem ?? TableMissing, steps[^1]);
        }

        var liability = Round(Math.Max(0m, rate * baseAmount));
        steps.Add(Invariant($"liability: {rate} x {baseAmount} = {liability}"));
        if (policy.Threshold is { } threshold)
        {
            if (Value(threshold.Table, baseAmount, StatutoryTableValues.Ceiling) is not { } limit)
            {
                return Fail(problem ?? TableMissing, steps[^1]);
            }

            var nothing = threshold.Comparison == AtMost ? baseAmount <= limit : baseAmount < limit;
            if (nothing)
            {
                liability = 0m;
                steps.Add(Invariant($"base {baseAmount} {(threshold.Comparison == AtMost ? "at most" : "below")} the threshold {limit}: nothing is due"));
            }
        }

        if (policy.CeilingTable is { } ceilingTable && liability > 0m)
        {
            if (Value(ceilingTable, baseAmount, StatutoryTableValues.Ceiling) is not { } ceiling)
            {
                return Fail(problem ?? TableMissing, steps[^1]);
            }

            if (liability > ceiling)
            {
                steps.Add(Invariant($"liability {liability} above the ceiling {ceiling}: {ceiling}"));
                liability = ceiling;
            }
        }

        // Shares by region: the allocation table's keyed rows, adding up to exactly one; the last share takes the rounding rest so the shares add up to the liability.
        var shares = new List<CompanyFundShare>();
        if (policy.AllocationTable is { } allocation)
        {
            if (!tables.TryGetValue(allocation, out var table))
            {
                return Fail(TableMissing, Invariant($"table {allocation} has no version in force"));
            }

            if (table.Kind != StatutoryTableValues.Rate || table.Rows.Any(r => r.Key is null || r.Rate is null))
            {
                return Fail(TableKind, Invariant($"{allocation}: an allocation is a rate table with one keyed row per region"));
            }

            var rows = table.Rows.OrderBy(r => r.Seq).ToList();
            var whole = rows.Sum(r => r.Rate!.Value);
            if (whole != 1m || rows.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            {
                return Fail(AllocationNotWhole, Invariant($"{allocation}: shares add up to {whole}, not 1, or a region is repeated"));
            }

            var given = 0m;
            for (var i = 0; i < rows.Count; i++)
            {
                // Review S1.54d finding 7: a rounded share never takes more than is left, so no region (the last included) goes below zero when the mode rounds up.
                var amount = i == rows.Count - 1 ? liability - given : Math.Min(Round(liability * rows[i].Rate!.Value), liability - given);
                given += amount;
                shares.Add(new CompanyFundShare(rows[i].Key!, rows[i].Rate!.Value, amount));
            }

            steps.Add(Invariant($"shares by {allocation}: {string.Join(", ", shares.Select(s => Invariant($"{s.Region} {s.Share} = {s.Amount}")))}"));
        }

        if (policy.Workers is not { } workers)
        {
            return new CompanyFundOutcome(null, rate, liability, shares, [], null, null, steps);
        }

        // Who is eligible: the rule, then the minimum service, then the wage limit.
        decimal? wageLimit = null;
        if (workers.WageLimit is { } wl)
        {
            if (Value(wl.Table, 0m, StatutoryTableValues.Ceiling) is not { } limitValue)
            {
                return Fail(problem ?? TableMissing, steps[^1]);
            }

            wageLimit = limitValue;
        }

        var results = new List<CompanyFundPersonResult>();
        foreach (var person in people.OrderBy(x => x.EmploymentId))
        {
            string? reason = null;
            if (!person.RuleMet)
            {
                reason = ReasonRule;
            }
            else if (person.ServiceDays < workers.MinimumServiceDays)
            {
                reason = ReasonService;
            }
            else if (wageLimit is { } cap)
            {
                var wage = workers.WageLimit!.Basis == Annual ? person.Wages : person.PeriodsPaid == 0 ? 0m : PayRounding.Internal(person.Wages / person.PeriodsPaid);
                if (wage > cap)
                {
                    reason = ReasonWageLimit;
                }
            }

            results.Add(new CompanyFundPersonResult(person.EmploymentId, person.Region, person.ServiceDays, person.Wages, reason is null, reason, null));
        }

        var eligible = results.Where(r => r.Eligible).ToList();
        steps.Add(Invariant($"workers: {results.Count} employed in the year, {eligible.Count} eligible (minimum service {workers.MinimumServiceDays} days{(wageLimit is { } w2 ? Invariant($", wage limit {w2} {workers.WageLimit!.Basis}") : string.Empty)})"));
        if (policy.Distribution is not { } distribution || eligible.Count == 0)
        {
            return new CompanyFundOutcome(null, rate, liability, shares, results, policy.Distribution is null ? null : 0m, policy.Distribution is null ? null : liability, steps);
        }

        decimal? perCap = null;
        if (distribution.CapTable is { } capTable)
        {
            if (Value(capTable, 0m, StatutoryTableValues.Ceiling) is not { } capValue)
            {
                return Fail(problem ?? TableMissing, steps[^1]);
            }

            perCap = capValue;
        }

        decimal Weight(CompanyFundPersonResult r) => distribution.Method switch
        {
            ByWages => Math.Max(0m, r.Wages),
            ByServiceDays => r.ServiceDays,
            _ => 1m,
        };

        var total = eligible.Sum(Weight);
        var distributed = 0m;
        var shared = new Dictionary<Guid, decimal>();
        foreach (var r in eligible)
        {
            var share = total <= 0m ? 0m : Round(liability * Weight(r) / total);
            if (perCap is { } c && share > c)
            {
                share = c;
            }

            shared[r.EmploymentId] = share;
            distributed += share;
        }

        if (distributed > liability)
        {
            // Rounding up every share could pass the liability: the largest shares give back the excess one unit at a time, in a stable order.
            var excess = distributed - liability;
            foreach (var id in shared.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Select(x => x.Key).ToList())
            {
                var back = Math.Min(excess, Math.Min(policy.RoundingUnit, shared[id]));
                shared[id] -= back;
                excess -= back;
                if (excess <= 0m)
                {
                    break;
                }
            }

            distributed = liability;
        }

        results = [.. results.Select(r => r with { Share = shared.TryGetValue(r.EmploymentId, out var s) ? s : null })];
        var undistributed = liability - distributed;
        steps.Add(Invariant($"distribution {distribution.Method}{(perCap is { } pc ? Invariant($", at most {pc} each") : string.Empty)}: {distributed} to {eligible.Count} workers, {undistributed} undistributed"));
        return new CompanyFundOutcome(null, rate, liability, shares, results, distributed, undistributed, steps);
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The <c>company_fund</c> check beyond the schema, registered beside the HR policy types.</summary>
public sealed class CompanyFundCheck : IPolicyParameterCheck
{
    public string PolicyType => CompanyFundPolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => CompanyFundRules.Check(parameters);
}
