using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The parameters of a <c>tax_rule</c> policy (slice S1.36 Build item 1, ruling Q1; FR-HRM-PAY-17, -21). Everything the law decides is a named parameter
/// with no default, filled in by the pack (after a payroll and tax professional validates it, AS-4, R-002, R-235) or by the customer's own version:
/// <list type="bullet">
/// <item><see cref="TaxYearStartMonth"/>: the month the tax year starts (must equal the pay group's);</item>
/// <item><see cref="TableDate"/>: which version of each table applies: the one in force on the first day of the tax year (<c>tax_year_start</c>) or on the
/// period's last day (<c>period_end</c>);</item>
/// <item><see cref="SlabTable"/>: the code of the slab table (kind <c>slab</c>);</item>
/// <item>the taxable base: component flag codes whose lines are added (<see cref="Include"/>), subtracted (<see cref="Subtract"/>) or never counted
/// (<see cref="Exclude"/>, which wins);</item>
/// <item><see cref="Projection"/>: one of <see cref="TaxProjection.Methods"/>;</item>
/// <item><see cref="Credits"/>: the declared credit kinds allowed, each reducing the income or the tax, capped by a table or not;</item>
/// <item><see cref="Surcharge"/>: none, or a rate (table of kind <c>rate</c>) applied when the income is above a threshold (table of kind <c>ceiling</c>),
/// on the tax or on the income above the threshold;</item>
/// <item><see cref="MinimumTaxTable"/>: none, or a table (slab or ceiling) giving the least annual tax;</item>
/// <item>rounding of the period's amount (<see cref="RoundingUnit"/>, <see cref="RoundingMode"/>);</item>
/// <item>whether a negative amount is refunded in an ordinary period (<see cref="RefundsInMonth"/>, ruling Q3) and at the true-up
/// (<see cref="RefundAtTrueUp"/>).</item>
/// </list>
/// No number of any law is in this code.
/// </summary>
public sealed record TaxRule(
    int TaxYearStartMonth,
    string TableDate,
    string SlabTable,
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Subtract,
    IReadOnlyList<string> Exclude,
    string Projection,
    IReadOnlyList<TaxCreditRule> Credits,
    TaxSurchargeRule Surcharge,
    string? MinimumTaxTable,
    decimal RoundingUnit,
    string RoundingMode,
    bool RefundsInMonth,
    bool RefundAtTrueUp,
    TaxIrregularRule? Irregular = null)
{
    /// <summary>
    /// S1.54c G2 (CR-126 S1.54c detail a, b): the partly exempt amounts, each an item (a component flag or an irregular kind) exempt up to the least of its limits over
    /// the tax year. Null (not written, so a rule without it keeps its stored form byte for byte) when the rule has none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TaxExemptionRule>? Exemptions { get; init; }

    /// <summary>S1.54d G11 (CR-126 S1.54d detail c): the elections the rule offers; null (not written) when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaxElectionsRule? Elections { get; init; }

    /// <summary>S1.54d G12 (CR-126 S1.54d detail d): the taxpayer class test and each class's slab table; null (not written) when the rule has one slab table for all.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaxpayerClassRule? TaxpayerClass { get; init; }

    /// <summary>Every table code the rule names (slab, caps, surcharge, minimum, irregular-payment rates, exemption and credit limits), in ordinal order.</summary>
    public IReadOnlyList<string> TableCodes() =>
    [
        .. new[] { SlabTable, Surcharge.RateTable, Surcharge.ThresholdTable, MinimumTaxTable }
            .Concat(Credits.Select(c => c.CapTable))
            .Concat(Credits.SelectMany(c => (c.Limits ?? []).Select(l => (string?)l.Table)))
            .Concat(Credits.Select(c => c.IncomeLimit?.Table))
            .Concat((Exemptions ?? []).SelectMany(e => e.ExemptUpTo.Select(l => (string?)l.Table)))
            .Concat(TaxpayerClass is null ? [] : TaxpayerClass.SlabTables.Select(t => (string?)t.Table).Append(TaxpayerClass.ThresholdTable))
            .Concat(Irregular is null ? [] : Irregular.Kinds.Select(k => k.RateTable).Append(Irregular.ArrearsOfEarlierYear.RateTable))
            .Where(c => c is not null).Select(c => c!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
    ];
}

/// <summary>
/// One limit of a partly exempt amount or of a credit (slice S1.54 part c, gaps G2 and G3; CR-126 S1.54c detail a, c). Every value is read from a table, never from the
/// rule itself, so an admin changes it by a new table version:
/// <list type="bullet">
/// <item><c>fixed</c>: the amount of a table of kind <c>ceiling</c>;</item>
/// <item><c>percent_of_base</c> (exemptions): a table of kind <c>rate</c> times the base, the lines of components carrying a flag of <see cref="Base"/> (earnings and
/// reimbursements added, deductions taken off, other kinds not counted);</item>
/// <item><c>percent_of_item</c> (exemptions) and <c>percent_of_claim</c> (credits): a <c>rate</c> table times the item itself, or the verified amount claimed;</item>
/// <item><c>percent_of_income</c> (credits): a <c>rate</c> table times the annual taxable income before credits;</item>
/// <item><c>per_unit</c> (credits): a <c>ceiling</c> table times the verified count of the declaration (children, for example).</item>
/// </list>
/// </summary>
public sealed record TaxLimit(string Method, string Table)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Base { get; init; }
}

/// <summary>The methods of <see cref="TaxLimit"/>.</summary>
public static class TaxLimits
{
    public const string Fixed = "fixed";
    public const string PercentOfBase = "percent_of_base";
    public const string PercentOfItem = "percent_of_item";
    public const string PercentOfClaim = "percent_of_claim";
    public const string PercentOfIncome = "percent_of_income";
    public const string PerUnit = "per_unit";

    public static readonly string[] ExemptionMethods = [Fixed, PercentOfBase, PercentOfItem];
    public static readonly string[] CreditMethods = [Fixed, PercentOfClaim, PercentOfIncome, PerUnit];
}

/// <summary>
/// A partly exempt amount (slice S1.54 part c, gap G2): the item is the lines of components carrying <see cref="Flag"/>, or of irregular kind
/// <see cref="IrregularKind"/> (exactly one is set), that are in the slab income; the exempt part is the least of the item and every limit of <see cref="ExemptUpTo"/>.
/// </summary>
public sealed record TaxExemptionRule(string Code, string? Flag, string? IrregularKind, IReadOnlyList<TaxLimit> ExemptUpTo);

/// <summary>A credit's income condition (gap G3): the credit counts only when the annual income before credits is <c>below</c> (or <c>at_most</c>) the ceiling table's amount.</summary>
public sealed record TaxIncomeLimit(string Table, string Comparison)
{
    public const string Below = "below";
    public const string AtMost = "at_most";
}

/// <summary>
/// The irregular-payment part of a rule (slice S1.36 Build item 7, ruling Q5; FR-HRM-PAY-18): the treatment of each irregular kind (the code a component
/// version carries in <c>tax_treatment</c>, from the pack's list) and the treatment of arrears that relate to an earlier tax year (a line whose
/// <c>period_start</c> is before the tax year's first day, S1.39). Which treatment applies to which kind is the law's choice: the pack fills it in after the
/// payroll and tax professional validates it (AS-4, R-235); a kind the rule does not name makes the employee incomplete, never regular by default.
/// </summary>
public sealed record TaxIrregularRule(IReadOnlyList<TaxIrregularKind> Kinds, TaxIrregularTreatment ArrearsOfEarlierYear);

/// <summary>One irregular kind and its treatment (<see cref="TaxIrregular.Treatments"/>); <paramref name="RateTable"/> only for <c>separate_rate</c>.</summary>
public sealed record TaxIrregularKind(string Kind, string Treatment, string? RateTable);

/// <summary>A treatment without a kind (the arrears of an earlier tax year).</summary>
public sealed record TaxIrregularTreatment(string Treatment, string? RateTable);

/// <summary>
/// The closed list of irregular-payment treatments (slice S1.36 Build item 7). Each is arithmetic, not law; which one applies to which kind is the pack's
/// choice. Worked examples below use the fictional TEST table of the unit tests (nothing up to 600,000; 5% of the excess up to 1,200,000; then 30,000 plus 15%
/// of the excess), a salary of 100,000 a month and a bonus of 120,000 paid in month 1 of 12 (projection <c>remaining_months_equal</c>):
/// <list type="bullet">
/// <item><see cref="Regular"/>: recurring pay: in this period's income and in the projection of the periods left (the S1.36a calculation);</item>
/// <item><see cref="InMonth"/>: added to this period's (and so the year's) income, never projected; the tax it causes is spread over the periods left
/// like any change of the year's income. Example: 1,200,000 + 120,000 = 1,320,000: 48,000; month 1 takes 48,000 / 12 = 4,000;</item>
/// <item><see cref="Averaged"/>: added to the year's income, and the extra annual tax it causes (annual tax with it less without it) is taken whole in this
/// period beside the usual share. Example: without 30,000 (2,500 a month), with 48,000: month 1 takes 2,500 + 18,000 = 20,500, later months 2,500;</item>
/// <item><see cref="SeparateRate"/>: kept out of the slab income and taxed on its own by the treatment's table (kind <c>rate</c>: the rate times the amount;
/// kind <c>slab</c>: the table's value at the amount), taken whole in this period. All of this period's lines of one table are added up and the table is read once at
/// their total, so paying the same money as two components never lowers the tax (review S1.36b finding 1). Example with a TEST rate table of 10%: month 1 takes 2,500 + 12,000;</item>
/// <item><see cref="Exempt"/>: not taxed and not in the taxable income.</item>
/// </list>
/// Arrears (a line of an earlier period, of this or an earlier tax year) whose treatment would be <see cref="Regular"/> count as <see cref="InMonth"/>: they
/// do not recur, so they are never projected (review S1.36b finding 2); year-to-date arrears are left out of the recurring pay that <c>annualise_current</c> averages.
/// </summary>
public static class TaxIrregular
{
    public const string Regular = "regular";
    public const string InMonth = "in_month";
    public const string Averaged = "averaged";
    public const string SeparateRate = "separate_rate";
    public const string Exempt = "exempt";

    public static readonly string[] Treatments = [Regular, InMonth, Averaged, SeparateRate, Exempt];
}

/// <summary>
/// A credit kind the rule allows: its code (the declaration line's kind), its effect and its cap table (none: no cap). S1.54c G3 (CR-126 S1.54c detail c): optional
/// further <see cref="Limits"/> (the allowed credit is the least of the verified amount, the cap table and every limit) and an <see cref="IncomeLimit"/>.
/// </summary>
public sealed record TaxCreditRule(string Kind, string Effect, string? CapTable)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TaxLimit>? Limits { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaxIncomeLimit? IncomeLimit { get; init; }

    /// <summary>Whether a declaration of this kind needs a count (a <c>per_unit</c> limit). Never written (review S1.54c finding 2: a frozen rule keeps its stored form).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsUnits => Limits?.Any(l => l.Method == TaxLimits.PerUnit) == true;
}

/// <summary>The surcharge of a rule: method <c>none</c>, or <c>rate_above_threshold</c> with its two tables and its base (<c>tax</c> or <c>income_above_threshold</c>).</summary>
public sealed record TaxSurchargeRule(string Method, string? RateTable, string? ThresholdTable, string? Base);

/// <summary>Reading and checking the <c>tax_rule</c> parameters (the JSON schema is in <c>policy-types.json</c>; this adds what it cannot say).</summary>
public static class TaxRulePolicy
{
    public const string PolicyType = "tax_rule";

    public const string TaxYearStart = "tax_year_start";
    public const string PeriodEnd = "period_end";
    public const string ReduceIncome = "reduce_income";
    public const string ReduceTax = "reduce_tax";
    public const string None = "none";
    public const string RateAboveThreshold = "rate_above_threshold";
    public const string OnTax = "tax";
    public const string OnIncomeAboveThreshold = "income_above_threshold";
    public const string MinimumByTable = "table";

    public static readonly string[] RoundingModes = ["half_up", "half_even", "up", "down"];

    private static readonly string[] BaseLists = ["include", "subtract", "exclude"];

    private static readonly string[] SurchargeFields = ["rateTable", "thresholdTable", "base"];

    private const string K = "errors.hrm.pay.tax.rule.";
    public const string SurchargeTablesMissing = K + "surcharge_tables_missing";
    public const string SurchargeTablesNotAllowed = K + "surcharge_tables_not_allowed";
    public const string MinimumTableMissing = K + "minimum_table_missing";
    public const string MinimumTableNotAllowed = K + "minimum_table_not_allowed";
    public const string CreditKindRepeated = K + "credit_kind_repeated";
    public const string FlagInTwoLists = K + "flag_in_two_lists";
    public const string RoundingUnitNotPositive = K + "rounding_unit_not_positive";
    public const string IrregularRateTableMissing = K + "irregular_rate_table_missing";
    public const string IrregularRateTableNotAllowed = K + "irregular_rate_table_not_allowed";
    public const string IrregularKindRepeated = K + "irregular_kind_repeated";
    public const string ExemptionItem = K + "exemption_item";
    public const string ExemptionRepeated = K + "exemption_repeated";
    public const string ExemptionKindTreatment = K + "exemption_kind_treatment";
    public const string LimitBase = K + "limit_base";

    /// <summary>Every key <see cref="Check"/> answers with (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> CheckKeys { get; } =
        [
            SurchargeTablesMissing, SurchargeTablesNotAllowed, MinimumTableMissing, MinimumTableNotAllowed, CreditKindRepeated, FlagInTwoLists, RoundingUnitNotPositive,
            IrregularRateTableMissing, IrregularRateTableNotAllowed, IrregularKindRepeated, ExemptionItem, ExemptionRepeated, ExemptionKindTreatment, LimitBase,
            .. TaxElections.CheckKeys,
        ];

    /// <summary>The rule of a parameter object that passed the schema and <see cref="Check"/>.</summary>
    /// <summary>
    /// Whether a component with these flags and this irregular kind is taxed together with the month's pay, so that a run which pays no month cannot work it out (R-445): it enters the base and the rule names no
    /// treatment that stands alone for it (a separate rate, or exempt).
    /// </summary>
    public static bool NeedsTheMonth(TaxRule rule, IReadOnlyCollection<string> flags, string? kind)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(flags);
        return flags.Any(f => rule.Include.Contains(f, StringComparer.Ordinal) || rule.Subtract.Contains(f, StringComparer.Ordinal)) && !flags.Any(f => rule.Exclude.Contains(f, StringComparer.Ordinal))
            && (kind is null || rule.Irregular?.Kinds.FirstOrDefault(k => k.Kind == kind)?.Treatment is not (TaxIrregular.SeparateRate or TaxIrregular.Exempt));
    }

    public static TaxRule Read(JsonElement p)
    {
        static IReadOnlyList<string> List(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : [];
        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var b = p.GetProperty("base");
        var s = p.GetProperty("surcharge");
        var m = p.GetProperty("minimumTax");
        var r = p.GetProperty("rounding");
        var credits = p.GetProperty("credits").EnumerateArray()
            .Select(c => new TaxCreditRule(c.GetProperty("kind").GetString()!, c.GetProperty("effect").GetString()!, Text(c, "capTable"))
            {
                Limits = c.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array ? ReadLimits(limits) : null,
                IncomeLimit = c.TryGetProperty("incomeLimit", out var il) && il.ValueKind == JsonValueKind.Object
                    ? new TaxIncomeLimit(il.GetProperty("table").GetString()!, il.GetProperty("comparison").GetString()!) : null,
            }).ToList();
        return new TaxRule(
            p.GetProperty("taxYearStartMonth").GetInt32(),
            p.GetProperty("tableDate").GetString()!,
            p.GetProperty("slabTable").GetString()!,
            List(b, "include"), List(b, "subtract"), List(b, "exclude"),
            p.GetProperty("projection").GetString()!,
            credits,
            new TaxSurchargeRule(s.GetProperty("method").GetString()!, Text(s, "rateTable"), Text(s, "thresholdTable"), Text(s, "base")),
            m.GetProperty("method").GetString() == MinimumByTable ? Text(m, "table") : null,
            r.GetProperty("unit").GetDecimal(),
            r.GetProperty("mode").GetString()!,
            p.GetProperty("refundsInMonth").GetBoolean(),
            p.GetProperty("refundAtTrueUp").GetBoolean(),
            p.TryGetProperty("irregularPayments", out var ir) && ir.ValueKind == JsonValueKind.Object ? ReadIrregular(ir) : null)
        {
            Exemptions = p.TryGetProperty("exemptions", out var ex) && ex.ValueKind == JsonValueKind.Array
                ? [.. ex.EnumerateArray().Select(e => new TaxExemptionRule(e.GetProperty("code").GetString()!, Text(e, "flag"), Text(e, "irregularKind"), ReadLimits(e.GetProperty("exemptUpTo"))))]
                : null,
            Elections = TaxElections.ReadElections(p),
            TaxpayerClass = TaxElections.ReadClass(p),
        };
    }

    private static List<TaxLimit> ReadLimits(JsonElement list) =>
        [.. list.EnumerateArray().Select(l => new TaxLimit(l.GetProperty("method").GetString()!, l.GetProperty("table").GetString()!)
        {
            Base = l.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Array ? [.. b.EnumerateArray().Select(x => x.GetString()!)] : null,
        })];

    private static TaxIrregularRule ReadIrregular(JsonElement ir)
    {
        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var kinds = ir.GetProperty("kinds").EnumerateArray()
            .Select(k => new TaxIrregularKind(k.GetProperty("kind").GetString()!, k.GetProperty("treatment").GetString()!, Text(k, "rateTable"))).ToList();
        var arrears = ir.GetProperty("arrearsOfEarlierYear");
        return new TaxIrregularRule(kinds, new TaxIrregularTreatment(arrears.GetProperty("treatment").GetString()!, Text(arrears, "rateTable")));
    }

    /// <summary>What the schema cannot say: the tables each surcharge and minimum-tax method needs (and only then), one entry per credit kind, a flag in one list only, a positive rounding unit.</summary>
    public static IReadOnlyDictionary<string, string[]> Check(JsonElement p)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (p.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        static bool Has(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String;
        if (p.TryGetProperty("surcharge", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("method", out var sm))
        {
            var needs = sm.GetString() == RateAboveThreshold;
            foreach (var name in SurchargeFields)
            {
                if (needs && !Has(s, name))
                {
                    errors["surcharge." + name] = [SurchargeTablesMissing];
                }
                else if (!needs && s.TryGetProperty(name, out _))
                {
                    errors["surcharge." + name] = [SurchargeTablesNotAllowed];
                }
            }
        }

        if (p.TryGetProperty("minimumTax", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("method", out var mm))
        {
            if (mm.GetString() == MinimumByTable && !Has(m, "table"))
            {
                errors["minimumTax.table"] = [MinimumTableMissing];
            }
            else if (mm.GetString() != MinimumByTable && m.TryGetProperty("table", out _))
            {
                errors["minimumTax.table"] = [MinimumTableNotAllowed];
            }
        }

        if (p.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var i = 0;
            foreach (var c in credits.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && !seen.Add(kind.GetString()!))
                {
                    errors[string.Create(CultureInfo.InvariantCulture, $"credits[{i}].kind")] = [CreditKindRepeated];
                }

                i++;
            }
        }

        if (p.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Object)
        {
            var lists = BaseLists
                .Select(n => (Name: n, Codes: b.TryGetProperty(n, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : []))
                .ToList();
            foreach (var (name, codes) in lists)
            {
                if (codes.Any(c => lists.Any(o => o.Name != name && o.Codes.Contains(c))) || codes.Distinct().Count() != codes.Count)
                {
                    errors["base." + name] = [FlagInTwoLists];
                }
            }
        }

        if (p.TryGetProperty("rounding", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.Number && unit.GetDecimal() <= 0m)
        {
            errors["rounding.unit"] = [RoundingUnitNotPositive];
        }

        CheckExemptions(p, errors);
        TaxElections.Check(p, errors);
        if (p.TryGetProperty("irregularPayments", out var ir) && ir.ValueKind == JsonValueKind.Object)
        {
            // A rate table with separate_rate and only then; each kind once (slice S1.36 Build item 7).
            void Treatment(JsonElement t, string path)
            {
                if (t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("treatment", out var tr) || tr.ValueKind != JsonValueKind.String)
                {
                    return;
                }

                var needs = tr.GetString() == TaxIrregular.SeparateRate;
                if (needs && !Has(t, "rateTable"))
                {
                    errors[path + ".rateTable"] = [IrregularRateTableMissing];
                }
                else if (!needs && t.TryGetProperty("rateTable", out _))
                {
                    errors[path + ".rateTable"] = [IrregularRateTableNotAllowed];
                }
            }

            if (ir.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var i = 0;
                foreach (var k in kinds.EnumerateArray())
                {
                    var path = string.Create(CultureInfo.InvariantCulture, $"irregularPayments.kinds[{i}]");
                    if (k.ValueKind == JsonValueKind.Object && k.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && !seen.Add(kind.GetString()!))
                    {
                        errors[path + ".kind"] = [IrregularKindRepeated];
                    }

                    Treatment(k, path);
                    i++;
                }
            }

            if (ir.TryGetProperty("arrearsOfEarlierYear", out var arrears))
            {
                Treatment(arrears, "irregularPayments.arrearsOfEarlierYear");
            }
        }

        return errors;
    }

    /// <summary>
    /// S1.54c G2 (CR-126 S1.54c detail a): each exemption names exactly one item (a flag or an irregular kind), a code, a flag and a kind once across the rule; an
    /// irregular kind it names is mapped by <c>irregularPayments</c> to <c>regular</c> or <c>in_month</c> (only the slab income is exempted); a limit has a base exactly
    /// when its method is <c>percent_of_base</c>.
    /// </summary>
    private static void CheckExemptions(JsonElement p, Dictionary<string, string[]> errors)
    {
        if (!p.TryGetProperty("exemptions", out var ex) || ex.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        static string? Text(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var treatments = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (p.TryGetProperty("irregularPayments", out var ir) && ir.ValueKind == JsonValueKind.Object && ir.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
        {
            foreach (var k in kinds.EnumerateArray())
            {
                if (Text(k, "kind") is { } kind)
                {
                    treatments.TryAdd(kind, Text(k, "treatment"));
                }
            }
        }

        var codes = new HashSet<string>(StringComparer.Ordinal);
        var items = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        foreach (var e in ex.EnumerateArray())
        {
            var path = string.Create(CultureInfo.InvariantCulture, $"exemptions[{i++}]");
            if (e.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (Text(e, "code") is { } code && !codes.Add(code))
            {
                errors[path + ".code"] = [ExemptionRepeated];
            }

            var flag = Text(e, "flag");
            var kind = Text(e, "irregularKind");
            if ((flag is null) == (kind is null))
            {
                errors[path] = [ExemptionItem];
            }
            else if (!items.Add(flag is null ? "kind:" + kind : "flag:" + flag))
            {
                errors[path + (flag is null ? ".irregularKind" : ".flag")] = [ExemptionRepeated];
            }
            else if (kind is not null && (!treatments.TryGetValue(kind, out var treatment) || treatment is not (TaxIrregular.Regular or TaxIrregular.InMonth)))
            {
                errors[path + ".irregularKind"] = [ExemptionKindTreatment];
            }

            if (e.TryGetProperty("exemptUpTo", out var limits) && limits.ValueKind == JsonValueKind.Array)
            {
                var n = 0;
                foreach (var l in limits.EnumerateArray())
                {
                    var hasBase = l.ValueKind == JsonValueKind.Object && l.TryGetProperty("base", out _);
                    if (Text(l, "method") is { } method && (method == TaxLimits.PercentOfBase) != hasBase)
                    {
                        errors[string.Create(CultureInfo.InvariantCulture, $"{path}.exemptUpTo[{n}].base")] = [LimitBase];
                    }

                    n++;
                }
            }
        }
    }
}

/// <summary>The <c>tax_rule</c> check beyond the schema, registered beside the HR policy types.</summary>
public sealed class TaxRuleCheck : IPolicyParameterCheck
{
    public string PolicyType => TaxRulePolicy.PolicyType;

    public IReadOnlyDictionary<string, string[]> Check(JsonElement parameters) => TaxRulePolicy.Check(parameters);
}

/// <summary>A line of an earlier result of the tax year (this employer), summed by component kind and the flags its component version had on that period's last day.</summary>
/// <para>S1.36b: <paramref name="IrregularKind"/> is the component version's <c>tax_treatment</c> code then; <paramref name="EarlierYear"/> marks arrears of an earlier
/// tax year (the line's <c>period_start</c> before the tax year's first day); <paramref name="Arrears"/> marks arrears of any earlier period (the line's <c>period_start</c>
/// before its own result's period start; review S1.36b finding 2): never recurring pay.</para>
public sealed record TaxYearToDateLine(string Kind, IReadOnlyList<string> Flags, decimal Amount, string? IrregularKind = null, bool EarlierYear = false, bool Arrears = false)
{
    /// <summary>
    /// S1.54d G11 (review S1.54d finding 1): the earlier tax year an arrears line relates to, written only for an employee with a verified arrears election (null, not
    /// written, otherwise, so a snapshot without an election keeps its stored form).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? RelatesTo { get; init; }
}

/// <summary>Whether two readings of a tax year to date are the same money (S1.83b, R-2129).</summary>
public static class TaxYearToDate
{
    /// <summary>
    /// True when both hold the same amounts by component kind, flags, irregular kind and arrears. A component without a flag is in no tax base and is no tax (an expense paid back, a loan installment), so it
    /// makes no difference; nor do lines that add up to nothing. <c>RelatesTo</c> only splits an amount further and is left out.
    /// </summary>
    public static bool Same(IReadOnlyList<TaxYearToDateLine> one, IReadOnlyList<TaxYearToDateLine> other)
    {
        ArgumentNullException.ThrowIfNull(one);
        ArgumentNullException.ThrowIfNull(other);
        var (a, b) = (Sums(one), Sums(other));
        return a.Count == b.Count && a.All(x => b.TryGetValue(x.Key, out var amount) && amount == x.Value);
    }

    private static Dictionary<(string Kind, string Flags, string? Irregular, bool EarlierYear, bool Arrears), decimal> Sums(IReadOnlyList<TaxYearToDateLine> lines) =>
        lines.Where(l => l.Flags.Count > 0)
            .GroupBy(l => (l.Kind, string.Join(',', l.Flags.Order(StringComparer.Ordinal)), l.IrregularKind, l.EarlierYear, l.Arrears))
            .Select(g => (g.Key, Amount: g.Sum(l => l.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount);
}

/// <summary>The verified amount of one declared credit kind for the tax year (only amounts HR verified, ruling of S1.36 Build item 8).</summary>
public sealed record TaxCreditAmount(string Kind, decimal Verified)
{
    /// <summary>S1.54c G3: the verified count of the kind's lines (null when no line carries one; not written then).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Units { get; init; }
}

/// <summary>
/// What the tax calculator froze for one employee when the snapshot was taken (FR-HRM-PAY-31): the rule (policy version and parameters), the tables it
/// names (versions chosen by the rule's table date, the company's own before the tenant-wide one), the periods of the tax year (in the year, left including
/// this one, earlier periods with a result), the true-up reason (<c>year_end</c>, <c>leaver</c> or null), the year to date of this employer, the previous
/// employers' income and tax (S1.36b records them), the verified credits, and a problem found while freezing. Ids, codes and amounts only. S1.36b: the income
/// this employer taxed at a separate rate earlier in the tax year and the tax it took on it (<c>pay_results.separate_taxed_income</c> and <c>separate_tax</c>),
/// kept out of the slab income and out of the tax deducted against the slabs.
/// </summary>
public sealed record TaxFrozen(
    string? Problem,
    string? ProblemDetail,
    Guid? PolicyVersionId,
    string? PolicyCode,
    TaxRule? Rule,
    int TaxYear,
    int PeriodsInYear,
    int PeriodsLeft,
    int PeriodsPaid,
    string? TrueUp,
    IReadOnlyList<TaxYearToDateLine> YearToDate,
    decimal PreviousIncome,
    decimal PreviousTax,
    IReadOnlyList<TaxCreditAmount> Credits,
    IReadOnlyList<SnapshotTable> Tables,
    decimal SeparateIncomeEarlier = 0m,
    decimal SeparateTaxEarlier = 0m)
{
    public const string YearEnd = "year_end";
    public const string Leaver = "leaver";

    /// <summary>S1.54d G11: the verified elections of the employee for the tax year (null, not written, when none: a snapshot without one keeps its stored form).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TaxElectionFrozen>? Elections { get; init; }

    /// <summary>S1.54d G12: the recorded taxpayer class of the tax year (null, not written, when the rule has no class test or no record exists).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaxClassFrozen? Class { get; init; }

    /// <summary>A freeze that found a problem (no rule, a rule that does not fit the pay group, a table missing, no period left).</summary>
    public static TaxFrozen Failed(string problem, string? detail, int taxYear) => new(problem, detail, null, null, null, taxYear, 0, 0, 0, null, [], 0m, 0m, [], []);
}

/// <summary>The closed list of projection methods (ruling Q1; R-236): a method is arithmetic, not law; which one applies is the pack's choice.</summary>
public static class TaxProjection
{
    /// <summary>
    /// Every remaining period of the tax year is expected to pay this period's taxable income.
    /// Worked example (fictional): this period 100,000, four periods left including this one: projected 100,000 x 3 = 300,000.
    /// </summary>
    public const string RemainingMonthsEqual = "remaining_months_equal";

    /// <summary>
    /// Every remaining period is expected to pay the average taxable income of the periods this employer paid in the tax year so far, this one included.
    /// Worked example (fictional): earlier periods paid 90,000 and 110,000, this period 130,000 (average 330,000 / 3 = 110,000), three periods left
    /// including this one: projected 110,000 x 2 = 220,000.
    /// </summary>
    public const string AnnualiseCurrent = "annualise_current";

    public static readonly string[] Methods = [RemainingMonthsEqual, AnnualiseCurrent];

    /// <summary>The income expected in the periods after this one (none at a true-up).</summary>
    public static decimal Projected(string method, decimal thisPeriod, decimal earlierThisEmployer, int periodsPaid, int periodsLeft) => method switch
    {
        _ when periodsLeft <= 1 => 0m,
        RemainingMonthsEqual => PayRounding.Internal(thisPeriod * (periodsLeft - 1)),
        AnnualiseCurrent => PayRounding.Internal((earlierThisEmployer + thisPeriod) / (periodsPaid + 1) * (periodsLeft - 1)),
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown projection method."),
    };
}

/// <summary>The value of a statutory table at an amount (slice S1.36 Build item 2): a slab's bracket, a ceiling's amount or a rate, with the trace text.</summary>
public static class StatutoryTableValues
{
    public const string Slab = "slab";
    public const string Ceiling = "ceiling";
    public const string Rate = "rate";

    /// <summary>
    /// <list type="bullet">
    /// <item><c>slab</c>: the unkeyed row whose bounds hold the amount (lower bound included, upper bound excluded, an empty bound open), worked out as the
    /// row's fixed amount plus its rate times the excess over its lower bound;</item>
    /// <item><c>ceiling</c>: the fixed amount of the table's one unkeyed row;</item>
    /// <item><c>rate</c>: the rate of the table's one unkeyed row.</item>
    /// </list>
    /// Null with a problem key when the table is of another kind than allowed or has no fitting row. Every value names the table, its version and the row.
    /// </summary>
    public static (decimal? Value, string Text, string? Problem) At(SnapshotTable table, decimal amount, params string[] kinds)
    {
        ArgumentNullException.ThrowIfNull(table);
        var head = Invariant($"{table.Code} (version {table.TableId} from {table.ValidFrom:yyyy-MM-dd})");
        if (!kinds.Contains(table.Kind))
        {
            return (null, Invariant($"{head}: kind {table.Kind}, expected {string.Join(" or ", kinds)}"), TaxCalculation.TableKind);
        }

        var rows = table.Rows.Where(r => r.Key is null).ToList();
        if (table.Kind == Slab)
        {
            var row = rows.FirstOrDefault(r => (r.Lower is null || r.Lower <= amount) && (r.Upper is null || amount < r.Upper));
            if (row is null)
            {
                return (null, Invariant($"{head}: no row holds {amount}"), TaxCalculation.TableRowMissing);
            }

            var lower = row.Lower ?? 0m;
            var value = PayRounding.Internal((row.FixedAmount ?? 0m) + ((row.Rate ?? 0m) * (amount - lower)));
            return (value, Invariant($"{head} row {row.Seq} [{row.Lower}, {row.Upper}): {row.FixedAmount ?? 0m} + {row.Rate ?? 0m} x ({amount} - {lower}) = {value}"), null);
        }

        if (rows.Count != 1 || (table.Kind == Ceiling ? rows[0].FixedAmount : rows[0].Rate) is not { } single)
        {
            return (null, Invariant($"{head}: needs exactly one row with a {(table.Kind == Ceiling ? "fixed amount" : "rate")}"), TaxCalculation.TableRowMissing);
        }

        return (single, Invariant($"{head} row {rows[0].Seq}: {single}"), null);
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The answer of <see cref="TaxCalculation.Calculate"/>; <paramref name="Breakdown"/> is the figures in a structured form (S1.36b, the plain-language explanation and the preview).</summary>
public sealed record TaxOutcome(decimal? Amount, string? Problem, IReadOnlyList<string> Steps, IReadOnlyDictionary<string, decimal> Facts, bool Refund, TaxBreakdown? Breakdown = null);

/// <summary>
/// The figures of one employee's tax for one period (slice S1.36b Build item 11: the tax part of the trace in plain language; amounts only, salary-class data):
/// this period's taxable income by treatment, the year to date of this employer and of previous employers, the projection, the annual income and tax, the
/// extra tax of averaged payments, the separate-rate tax, what was deducted before, the periods the remainder is spread over and the period's amount.
/// </summary>
public sealed record TaxBreakdown(
    decimal ThisPeriodRegular,
    decimal ThisPeriodInMonth,
    decimal ThisPeriodAveraged,
    decimal ThisPeriodSeparate,
    decimal ThisPeriodExempt,
    decimal EarlierTaxable,
    decimal EarlierSeparateIncome,
    decimal PreviousIncome,
    decimal PreviousTax,
    decimal Projected,
    int PeriodsLeft,
    decimal CreditsAgainstIncome,
    decimal AnnualIncome,
    decimal CreditsAgainstTax,
    decimal AnnualTax,
    decimal AveragedExtraTax,
    decimal TaxDeducted,
    decimal SeparateTax,
    decimal Amount,
    string? TrueUp,
    bool Refund,
    decimal ExemptByCap = 0m);

/// <summary>
/// Income tax of one employee for one period (slice S1.36 Build items 3, 4 and 7; FR-HRM-PAY-17, -18, -21, -22), a pure function of the frozen data and the
/// lines worked out before the tax component. Decimal throughout, no clock, no number of any law:
/// <list type="number">
/// <item>this period's taxable lines (component flags in the rule's include list, less those in its subtract list; exclude wins), each by its treatment
/// (<see cref="TaxIrregular"/>: the line's irregular kind in the rule, regular when it has none; arrears of an earlier tax year by the rule's arrears
/// treatment);</item>
/// <item>the year to date of this employer (earlier results of the tax year, ruling Q2) by the same base, less exempt lines and the income taxed at a
/// separate rate; its tax deducted (deduction lines flagged <c>income_tax</c>) less the separate-rate tax;</item>
/// <item>the income expected in the remaining periods by the rule's projection method, from regular income only (none at a true-up);</item>
/// <item>annual taxable income = year to date + this period (regular and in-month) + previous employers + projected, less the credits that reduce income
/// (each capped by its table), never below zero;</item>
/// <item>annual tax from the slab table, less the credits that reduce tax (capped), never below zero; then the surcharge; then the minimum tax; with averaged
/// payments the same again on the income with them: the difference is taken whole in this period;</item>
/// <item>this period's tax = (annual tax - tax deducted this year by this and previous employers) / periods left including this one, plus the averaged extra;
/// a negative amount is a refund only when the rule allows it (in an ordinary period or at the true-up), else zero and the difference waits; plus the
/// separate-rate tax of this period's lines; rounded by the rule's unit and mode.</item>
/// </list>
/// S1.54c (CR-126 S1.54c detail a to d; gaps G2, G3): the partly exempt items of the rule's <c>exemptions</c> are worked out over the tax year (item and base to date plus
/// the projection of their regular pay) and the exempt part is taken off the annual income (the figures to date off <c>taxable_income_ytd</c>); a credit's further limits
/// and income condition cap it at the least of them.
/// Facts for the result row: <c>taxable_income_ytd</c> (this employer, every taxable treatment, this period included), <c>tax_ytd</c> (this employer, this
/// period's tax included), <c>separate_taxed_income</c> and <c>separate_tax</c> (this period's income taxed at a separate rate and the tax on it).
/// </summary>
public static class TaxCalculation
{
    /// <summary>The flag of the components this calculator works out (the pack sets it beside <c>statutory</c>).</summary>
    public const string IncomeTaxFlag = "income_tax";

    private const string P = "errors.hrm.pay.tax.";
    public const string NoRule = P + "no_rule";
    public const string RuleInvalid = P + "rule_invalid";
    public const string YearMismatch = P + "year_mismatch";
    public const string PeriodMissing = P + "period_missing";
    public const string TableMissing = P + "table_missing";
    public const string TableKind = P + "table_kind";
    public const string TableRowMissing = P + "table_row_missing";
    public const string TableCurrency = P + "table_currency";
    public const string NotFrozen = P + "not_frozen";
    public const string SecondComponent = P + "second_component";
    public const string IrregularKindUnmapped = P + "irregular_kind_unmapped";
    public const string IrregularNotDefined = P + "irregular_not_defined";

    /// <summary>
    /// S1.39b: a taxable line of an off-cycle employee (a bonus, advance or correction run that pays no period) whose treatment needs the period's pay (regular,
    /// in month or averaged: the projection and the share of the annual tax are worked out from it). The engine never guesses it (AS-4): pay it with the regular run,
    /// or the tax rule names a separate-rate or exempt treatment for its irregular kind (R-445).
    /// </summary>
    public const string OffCycleTreatment = P + "off_cycle_treatment";

    /// <summary>S1.54d G11: a verified election the rule in force does not offer (fix the rule or the election; never applied silently).</summary>
    public const string ElectionNotOffered = P + "election_not_offered";

    /// <summary>S1.54d G11: an elected payment relates to a year the election has no figures for, or the year's slab table has no version.</summary>
    public const string ElectionYearMissing = P + "election_year_missing";

    /// <summary>S1.54d G12: the rule has a class test but the employee has no recorded class for the tax year (evaluate it first).</summary>
    public const string ClassMissing = P + "class_missing";

    /// <summary>S1.54d G12: the recorded class has no slab table in the rule (for example the other class before its table is supplied).</summary>
    public const string ClassNoTable = P + "class_no_table";

    /// <summary>Every problem key of the tax calculator (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } =
        [NoRule, RuleInvalid, YearMismatch, PeriodMissing, TableMissing, TableKind, TableRowMissing, TableCurrency, NotFrozen, SecondComponent, IrregularKindUnmapped, IrregularNotDefined,
         OffCycleTreatment, ElectionNotOffered, ElectionYearMissing, ClassMissing, ClassNoTable];

    public const string TaxableIncomeYtd = "taxable_income_ytd";
    public const string TaxYtd = "tax_ytd";
    public const string SeparateTaxedIncome = "separate_taxed_income";
    public const string SeparateTax = "separate_tax";

    /// <summary>The trace step that names the year-end adjustment (the true-up line of Build item 4).</summary>
    public const string YearEndAdjustment = "year_end_adjustment";

    /// <param name="f">The frozen data of the employee.</param>
    /// <param name="lines">The lines worked out before the tax component.</param>
    /// <param name="periodStart">The period's first day: a line whose <c>PeriodStart</c> is earlier is arrears (S1.39); null: no line is treated as arrears.</param>
    /// <param name="offCycle">
    /// S1.39b: the employee is paid only an off-cycle run's own inputs (<see cref="StatutoryContext.OffCycle"/>). Only treatments that stand alone are worked out: a
    /// separate rate (its table on this run's lines) and exempt; the slab share is the regular run's, so nothing of it is taken here and the year to date only grows by
    /// this run's lines. A taxable line of another treatment makes the employee incomplete (<see cref="OffCycleTreatment"/>).
    /// </param>
    public static TaxOutcome Calculate(TaxFrozen? f, IReadOnlyList<StatutoryLine> lines, DateOnly? periodStart = null, bool offCycle = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var steps = new List<string>();
        var facts = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        string? problemKey = null;
        if (f is null)
        {
            return Fail(NotFrozen, "no tax data was frozen for this employee");
        }

        if (f.Problem is { } frozenProblem)
        {
            return Fail(frozenProblem, f.ProblemDetail);
        }

        // One income tax component per employee: a second one would take the year's tax again (review S1.36a finding 8).
        if (lines.FirstOrDefault(l => l.Flags.TryGetValue(IncomeTaxFlag, out var on) && on) is { } earlierTax)
        {
            return Fail(SecondComponent, earlierTax.Code + " already took the income tax of this period");
        }

        var rule = f.Rule!;
        var tables = f.Tables.ToDictionary(t => t.Code, StringComparer.Ordinal);
        var yearStart = PayPeriodRules.TaxYearStart(f.TaxYear, rule.TaxYearStartMonth);
        steps.Add(Invariant($"rule {f.PolicyCode} (policy version {f.PolicyVersionId}), tax year {f.TaxYear}, projection {rule.Projection}, tables in force at {rule.TableDate}"));

        // S1.54d G12: the slab table of the employee's recorded taxpayer class (a rule without a class test keeps its one slab table).
        var slabTable = rule.SlabTable;
        if (rule.TaxpayerClass is { } classRule)
        {
            if (f.Class is not { } recorded)
            {
                return Fail(ClassMissing, Invariant($"rule {f.PolicyCode} has a taxpayer class test, but no class is recorded for tax year {f.TaxYear}"));
            }

            if (classRule.SlabOf(recorded.ClassCode) is not { } classSlab)
            {
                return Fail(ClassNoTable, Invariant($"taxpayer class {recorded.ClassCode} has no slab table in rule {f.PolicyCode}"));
            }

            slabTable = classSlab;
            steps.Add(Invariant($"taxpayer class {recorded.ClassCode} (record {recorded.RecordId}, {recorded.Basis}): slab table {classSlab}"));
        }

        // S1.54d G11: the verified elections of the tax year; one the rule does not offer stops the employee (never applied or dropped silently).
        var elections = f.Elections ?? [];
        var arrearsElection = elections.FirstOrDefault(e => e.Kind == TaxElections.ArrearsEarlierYears);
        var lossElection = elections.FirstOrDefault(e => e.Kind == TaxElections.LossOfEmployment);
        if ((arrearsElection is not null && rule.Elections?.ArrearsOfEarlierYears is null) || (lossElection is not null && rule.Elections?.LossOfEmployment is null))
        {
            return Fail(ElectionNotOffered, Invariant($"a verified election ({(arrearsElection is not null && rule.Elections?.ArrearsOfEarlierYears is null ? TaxElections.ArrearsEarlierYears : TaxElections.LossOfEmployment)}) is not offered by rule {f.PolicyCode}"));
        }

        var lossKinds = lossElection is null ? [] : rule.Elections!.LossOfEmployment!.Kinds;
        var electedArrears = new SortedDictionary<int, (decimal Amount, List<string> Codes)>();
        decimal electedLoss = 0m;
        var lossCodes = new List<string>();

        // S1.54c G2: the partly exempt items (by flag or irregular kind), this period's and earlier, and the regular part of each for its projection.
        var exemptions = rule.Exemptions ?? [];
        var itemThis = new decimal[exemptions.Count];
        var itemThisRegular = new decimal[exemptions.Count];
        var itemEarlier = new decimal[exemptions.Count];
        var itemEarlierRegular = new decimal[exemptions.Count];

        // 1. This period's base, by treatment.
        decimal regular = 0m, inMonth = 0m, averaged = 0m, separateIncome = 0m, exempt = 0m, separateTax = 0m;
        var parts = new List<string>();
        var separate = new List<(string Table, List<string> Codes, decimal Amount)>(); // by rate table, in the order first met
        foreach (var line in lines)
        {
            var sign = Sign(rule, line.Flags.Where(kv => kv.Value).Select(kv => kv.Key));
            if (sign == 0)
            {
                continue;
            }

            var earlierYear = line.PeriodStart is { } ps && ps < yearStart;
            var earlierPeriod = !earlierYear && line.PeriodStart is { } pp && periodStart is { } start && pp < start;

            // S1.54d G11: an elected payment leaves the slab income and is taxed below by its election (taken whole in this period, like a separate rate).
            if (earlierYear && arrearsElection is not null && line.PeriodStart is { } relates)
            {
                var relatesTo = TaxElections.TaxYearOf(relates, rule.TaxYearStartMonth);
                var held = electedArrears.GetValueOrDefault(relatesTo, (Amount: 0m, Codes: new List<string>()));
                held.Codes.Add(line.Code);
                electedArrears[relatesTo] = (held.Amount + (sign * line.Amount), held.Codes);
                parts.Add(Invariant($"{(sign > 0 ? "+" : "-")} {line.Code} {line.Amount} (elected: arrears of tax year {relatesTo})"));
                continue;
            }

            if (line.TaxTreatment is { } lossKind && lossKinds.Contains(lossKind, StringComparer.Ordinal))
            {
                electedLoss += sign * line.Amount;
                lossCodes.Add(line.Code);
                parts.Add(Invariant($"{(sign > 0 ? "+" : "-")} {line.Code} {line.Amount} (elected: average rate)"));
                continue;
            }

            if (Treat(line.TaxTreatment, earlierYear, line.Code) is not { } treated)
            {
                return Fail(problemKey!, steps[^1]);
            }

            var treatment = treated.Treatment == TaxIrregular.Regular && (earlierPeriod || earlierYear) ? TaxIrregular.InMonth : treated.Treatment;
            var amount = sign * line.Amount;
            if (offCycle && amount != 0m && treatment is not (TaxIrregular.SeparateRate or TaxIrregular.Exempt))
            {
                problemKey = OffCycleTreatment;
                return Fail(OffCycleTreatment, Invariant($"{line.Code} {line.Amount} ({treatment}) is paid off-cycle: only a separate-rate or exempt treatment is worked out without the period's pay"));
            }

            if (sign > 0 && treatment is (TaxIrregular.Regular or TaxIrregular.InMonth) && Item(line.Flags.Where(kv => kv.Value).Select(kv => kv.Key), line.TaxTreatment) is { } item)
            {
                itemThis[item] += amount;
                itemThisRegular[item] += treatment == TaxIrregular.Regular ? amount : 0m;
            }

            parts.Add(Invariant($"{(sign > 0 ? "+" : "-")} {line.Code} {line.Amount}{(treatment == TaxIrregular.Regular ? string.Empty : " (" + treatment + ")")}"));
            switch (treatment)
            {
                case TaxIrregular.InMonth: inMonth += amount; break;
                case TaxIrregular.Averaged: averaged += amount; break;
                case TaxIrregular.Exempt: exempt += amount; break;
                case TaxIrregular.SeparateRate:
                    var at = separate.FindIndex(x => x.Table == treated.RateTable);
                    if (at < 0)
                    {
                        separate.Add((treated.RateTable!, [line.Code], amount));
                    }
                    else
                    {
                        separate[at].Codes.Add(line.Code);
                        separate[at] = separate[at] with { Amount = separate[at].Amount + amount };
                    }

                    separateIncome += amount;
                    break;
                default: regular += amount; break;
            }
        }

        // Each separate-rate table is read once, at the total of this period's lines it covers.
        foreach (var (table, codes, amount) in separate)
        {
            if (Table(table, amount, StatutoryTableValues.Rate, StatutoryTableValues.Slab) is not { } value)
            {
                return Done(null);
            }

            var tax = tables[table].Kind == StatutoryTableValues.Rate ? PayRounding.Internal(value * amount) : value;
            separateTax += tax;
            steps.Add(Invariant($"separate rate by {table} on {string.Join(" + ", codes)} = {amount}: {tax}"));
        }

        // S1.54d G11: arrears of each earlier year at that year's slabs (the year's recorded income with and without them), and the loss-of-employment payments at the
        // average rate of the preceding years; both kept out of the slab income like a separate rate.
        foreach (var (arrearsYear, (amount, codes)) in electedArrears)
        {
            var figures = arrearsElection!.Years.FirstOrDefault(y => y.TaxYear == arrearsYear);
            if (figures?.Slab is not { } slab)
            {
                return Fail(ElectionYearMissing, Invariant($"election {arrearsElection.ElectionId}: {string.Join(" + ", codes)} relate to tax year {arrearsYear}, {(figures is null ? "for which the election records no figures" : "for which no slab table version was in force")}"));
            }

            // Review S1.54d finding 1: arrears of the same earlier year already paid in this tax year are part of that year's income below this batch.
            var paidBefore = f.YearToDate.Where(y => y.RelatesTo == arrearsYear).Sum(y => Sign(rule, y.Flags) * y.Amount);
            var below = figures.TaxableIncome + paidBefore;
            var (before, beforeText, beforeProblem) = StatutoryTableValues.At(slab, below, StatutoryTableValues.Slab);
            var (after, afterText, afterProblem) = StatutoryTableValues.At(slab, below + amount, StatutoryTableValues.Slab);
            if (before is not { } without || after is not { } with)
            {
                problemKey = beforeProblem ?? afterProblem ?? TableRowMissing;
                return Fail(problemKey, before is null ? beforeText : afterText);
            }

            var tax = PayRounding.Internal(with - without);
            separateIncome += amount;
            separateTax += tax;
            steps.Add(Invariant($"election {arrearsElection.ElectionId}: arrears of tax year {arrearsYear} ({string.Join(" + ", codes)}) {amount} at that year's slabs ({slab.Code} from {slab.ValidFrom:yyyy-MM-dd}): recorded {figures.TaxableIncome}{(paidBefore == 0m ? string.Empty : Invariant($" + paid earlier this tax year {paidBefore}"))}; tax on {below + amount} {with} - tax on {below} {without} = {tax}"));
        }

        if (lossCodes.Count > 0)
        {
            var loss = rule.Elections!.LossOfEmployment!;
            var years = new List<(decimal Income, decimal Tax)>();
            foreach (var priorYear in Enumerable.Range(f.TaxYear - loss.PrecedingYears, loss.PrecedingYears))
            {
                if (lossElection!.Years.FirstOrDefault(y => y.TaxYear == priorYear) is not { Tax: { } yearTax } figures)
                {
                    return Fail(ElectionYearMissing, Invariant($"election {lossElection!.ElectionId}: no income and tax recorded for tax year {priorYear} ({loss.PrecedingYears} preceding years)"));
                }

                years.Add((figures.TaxableIncome, yearTax));
            }

            var rate = TaxElections.AverageRate(loss.Method, years);
            var tax = PayRounding.Internal(rate * electedLoss);
            separateIncome += electedLoss;
            separateTax += tax;
            steps.Add(Invariant($"election {lossElection!.ElectionId}: {string.Join(" + ", lossCodes)} = {electedLoss} at the average rate of tax years {f.TaxYear - loss.PrecedingYears} to {f.TaxYear - 1} ({loss.Method}: {string.Join(", ", years.Select(y => Invariant($"{y.Tax}/{y.Income}")))}) {rate}: {tax}"));
        }

        var thisPeriod = regular + inMonth;
        steps.Add(Invariant($"taxable this period: {(parts.Count == 0 ? "none" : string.Join(" ", parts))}; regular {regular}, in month {inMonth}, averaged {averaged}, separate {separateIncome}, exempt {exempt}"));

        // 2. The year to date of this employer.
        decimal earlierTaxable = 0m, earlierRegular = 0m;
        foreach (var y in f.YearToDate)
        {
            var sign = Sign(rule, y.Flags);
            if (sign == 0)
            {
                continue;
            }

            // S1.54d G11: a payment an election covers counts as taxable income to date; the separate income stored on its result takes it out of the slab figures.
            // Review S1.54d finding 2: a covered line is never a partly exempt item of this year (the paying month left it out too). Its income counts here and the
            // separate income stored on its result takes it out again (a payment made before the election was verified stays in this year's slab income, R-503).
            var covered = (y.EarlierYear && arrearsElection is not null) || (y.IrregularKind is { } yk && lossKinds.Contains(yk, StringComparer.Ordinal));
            if ((covered ? new TaxIrregularTreatment(TaxIrregular.InMonth, null) : Treat(y.IrregularKind, y.EarlierYear, "year to date " + y.Kind)) is not { } treated)
            {
                return Fail(problemKey!, steps[^1]);
            }

            if (treated.Treatment != TaxIrregular.Exempt)
            {
                earlierTaxable += sign * y.Amount;
            }

            if (treated.Treatment == TaxIrregular.Regular && !y.EarlierYear && !y.Arrears)
            {
                earlierRegular += sign * y.Amount;
            }

            var ytdTreatment = treated.Treatment == TaxIrregular.Regular && (y.EarlierYear || y.Arrears) ? TaxIrregular.InMonth : treated.Treatment;
            if (!covered && sign > 0 && ytdTreatment is (TaxIrregular.Regular or TaxIrregular.InMonth) && Item(y.Flags, y.IrregularKind) is { } item)
            {
                itemEarlier[item] += sign * y.Amount;
                itemEarlierRegular[item] += ytdTreatment == TaxIrregular.Regular ? sign * y.Amount : 0m;
            }
        }

        var earlier = earlierTaxable - f.SeparateIncomeEarlier;
        // Tax deducted: deduction lines of components flagged income_tax (a component of another kind is not tax withheld; review S1.36a finding 7), less the
        // tax this employer took at a separate rate (it is not tax on the slab income).
        var taxDeducted = f.YearToDate.Where(y => y.Kind == "deduction" && y.Flags.Contains(IncomeTaxFlag, StringComparer.Ordinal)).Sum(y => y.Amount);
        var slabDeducted = taxDeducted - f.SeparateTaxEarlier;
        steps.Add(Invariant($"year to date of this employer ({f.PeriodsPaid} earlier periods): taxable {earlierTaxable}, of which at a separate rate {f.SeparateIncomeEarlier}; tax deducted {taxDeducted}, of which at a separate rate {f.SeparateTaxEarlier}"));
        steps.Add(Invariant($"previous employers this tax year: taxable {f.PreviousIncome}, tax deducted {f.PreviousTax}"));

        // S1.54c G2: the exempt part of each item over the tax year (projected) and to date; every period works it out again, so the true-up settles it.
        var left = f.TrueUp is null ? f.PeriodsLeft : 1;
        decimal exemptAnnual = 0m, exemptToDate = 0m;
        for (var item = 0; item < exemptions.Count; item++)
        {
            if (Exempt(item) is not { } part)
            {
                return Done(null);
            }

            exemptAnnual += part.Annual;
            exemptToDate += part.ToDate;
        }

        if (offCycle)
        {
            // S1.39b: an off-cycle run takes only the tax of its own separate-rate lines; the slab share stays with the period's regular run.
            var own = separateTax;
            if (own < 0m && !rule.RefundsInMonth)
            {
                steps.Add(Invariant($"negative {own}: no refund in an off-cycle run: 0"));
                own = 0m;
            }

            var ownRounded = Round(own, rule.RoundingUnit, rule.RoundingMode);
            steps.Add(Invariant($"off-cycle: the tax of this run's separate-rate lines only: {ownRounded}"));
            facts[TaxableIncomeYtd] = earlierTaxable + separateIncome - exemptToDate;
            facts[TaxYtd] = taxDeducted + ownRounded;
            facts[SeparateTaxedIncome] = separateIncome;
            facts[SeparateTax] = separateTax;
            return new TaxOutcome(ownRounded, null, steps, facts, ownRounded < 0m, new TaxBreakdown(
                0m, 0m, 0m, separateIncome, exempt, earlierTaxable, f.SeparateIncomeEarlier, f.PreviousIncome, f.PreviousTax, 0m, f.PeriodsLeft,
                0m, 0m, 0m, 0m, 0m, slabDeducted + f.PreviousTax, separateTax, ownRounded, null, ownRounded < 0m, exemptAnnual)); // off-cycle: nothing projected, so the year's figure is the one to date (review S1.54c finding 7)
        }

        // 3. Projection of regular income (none at a true-up).
        var projected = TaxProjection.Projected(rule.Projection, regular, earlierRegular, f.PeriodsPaid, left);
        steps.Add(f.TrueUp is null
            ? Invariant($"projected by {rule.Projection}: {f.PeriodsLeft - 1} periods after this one = {projected}")
            : Invariant($"true-up ({f.TrueUp}): nothing projected"));

        // 4 and 5. Annual income and tax without the averaged payments, then with them.
        var gross = PayRounding.Internal(earlier + thisPeriod + f.PreviousIncome + projected - exemptAnnual);
        steps.Add(exemptAnnual == 0m
            ? Invariant($"annual taxable income: {earlier} + {thisPeriod} + {f.PreviousIncome} + {projected} = {gross}")
            : Invariant($"annual taxable income: {earlier} + {thisPeriod} + {f.PreviousIncome} + {projected} - exempt {exemptAnnual} = {gross}"));
        if (Annual(gross, string.Empty) is not { } year)
        {
            return Done(null);
        }

        var extra = 0m;
        var withAveraged = year;
        if (averaged != 0m)
        {
            steps.Add(Invariant($"with averaged payments {averaged}: {gross + averaged}"));
            if (Annual(gross + averaged, "with averaged: ") is not { } more)
            {
                return Done(null);
            }

            withAveraged = more;
            extra = more.Tax - year.Tax;
            steps.Add(Invariant($"extra tax of averaged payments: {more.Tax} - {year.Tax} = {extra}, taken in this period"));
        }

        // 6. This period's share.
        var deducted = slabDeducted + f.PreviousTax;
        var due = year.Tax - deducted;
        var share = PayRounding.Internal((due / left) + extra);
        steps.Add(Invariant($"annual tax {year.Tax} - deducted {deducted} = {due}; / {left} periods{(extra == 0m ? string.Empty : Invariant($" + {extra}"))} = {share}"));
        var refundAllowed = f.TrueUp is null ? rule.RefundsInMonth : rule.RefundAtTrueUp;
        if (share < 0m && !refundAllowed)
        {
            steps.Add(Invariant($"negative {share}: no refund {(f.TrueUp is null ? "in the period, waits for the true-up" : "at the true-up")}: 0"));
            share = 0m;
        }

        var total = share + separateTax;
        if (total < 0m && !refundAllowed)
        {
            steps.Add(Invariant($"negative {total}: no refund: 0"));
            total = 0m;
        }
        else if (total < 0m)
        {
            steps.Add(Invariant($"refund {-total} allowed by the rule"));
        }

        var rounded = Round(total, rule.RoundingUnit, rule.RoundingMode);
        if (rounded != total)
        {
            steps.Add(Invariant($"rounding to {rule.RoundingUnit} ({rule.RoundingMode}): {total} to {rounded}"));
        }

        if (f.TrueUp is not null)
        {
            steps.Add(Invariant($"{YearEndAdjustment}: {f.TrueUp}: {rounded}"));
        }

        facts[TaxableIncomeYtd] = earlierTaxable + thisPeriod + averaged + separateIncome - exemptToDate;
        facts[TaxYtd] = taxDeducted + rounded;
        facts[SeparateTaxedIncome] = separateIncome;
        facts[SeparateTax] = separateTax;
        var refund = rounded < 0m;
        var breakdown = new TaxBreakdown(
            regular, inMonth, averaged, separateIncome, exempt, earlierTaxable, f.SeparateIncomeEarlier, f.PreviousIncome, f.PreviousTax, projected, left,
            withAveraged.IncomeCredits, withAveraged.Income, withAveraged.TaxCredits, withAveraged.Tax, extra, deducted, separateTax, rounded, f.TrueUp, refund, exemptAnnual);
        return new TaxOutcome(rounded, null, steps, facts, refund, breakdown);

        TaxOutcome Fail(string problem, string? detail)
        {
            if (detail is null || steps.Count == 0 || steps[^1] != detail)
            {
                steps.Add(detail is null ? problem : problem + ": " + detail);
            }

            return new TaxOutcome(null, problem, steps, facts, false);
        }

        TaxOutcome Done(decimal? amount) => new(amount, amount is null ? problemKey ?? TableMissing : null, steps, facts, false);

        // The treatment of a line by its irregular kind (null: regular), or for arrears of an earlier tax year; null with a problem when the rule does not say.
        TaxIrregularTreatment? Treat(string? kind, bool earlierYear, string what)
        {
            if (!earlierYear && kind is null)
            {
                return new TaxIrregularTreatment(TaxIrregular.Regular, null);
            }

            if (rule.Irregular is not { } ir)
            {
                problemKey = IrregularNotDefined;
                steps.Add(Invariant($"{what}: {(earlierYear ? "arrears of an earlier tax year" : "irregular kind " + kind)}, but the rule has no irregular-payment treatments"));
                return null;
            }

            if (earlierYear)
            {
                return ir.ArrearsOfEarlierYear;
            }

            if (ir.Kinds.FirstOrDefault(k => k.Kind == kind) is { } match)
            {
                return new TaxIrregularTreatment(match.Treatment, match.RateTable);
            }

            problemKey = IrregularKindUnmapped;
            steps.Add(Invariant($"{what}: the rule has no treatment for irregular kind {kind}"));
            return null;
        }

        // Credits, slabs, surcharge and minimum tax at an annual income before credits.
        (decimal Income, decimal Tax, decimal IncomeCredits, decimal TaxCredits)? Annual(decimal grossIncome, string label)
        {
            var income = grossIncome;
            var incomeCredits = 0m;
            foreach (var credit in rule.Credits.Where(c => c.Effect == TaxRulePolicy.ReduceIncome))
            {
                if (Allowed(credit, grossIncome) is not { } allowed)
                {
                    return null;
                }

                if (allowed != 0m)
                {
                    income -= allowed;
                    incomeCredits += allowed;
                    steps.Add(Invariant($"{label}credit {credit.Kind} reduces income by {allowed}: {income}"));
                }
            }

            if (income < 0m)
            {
                steps.Add(Invariant($"{label}income below zero ({income}): 0"));
                income = 0m;
            }

            if (Table(slabTable, income, StatutoryTableValues.Slab) is not { } tax)
            {
                return null;
            }

            var taxCredits = 0m;
            foreach (var credit in rule.Credits.Where(c => c.Effect == TaxRulePolicy.ReduceTax))
            {
                if (Allowed(credit, grossIncome) is not { } allowed)
                {
                    return null;
                }

                if (allowed != 0m)
                {
                    var before = tax;
                    tax = Math.Max(0m, tax - allowed);
                    taxCredits += before - tax;
                    steps.Add(Invariant($"{label}credit {credit.Kind} reduces tax by {allowed}: {tax}"));
                }
            }

            if (rule.Surcharge.Method == TaxRulePolicy.RateAboveThreshold)
            {
                if (Table(rule.Surcharge.ThresholdTable!, income, StatutoryTableValues.Ceiling) is not { } threshold
                    || Table(rule.Surcharge.RateTable!, income, StatutoryTableValues.Rate) is not { } rate)
                {
                    return null;
                }

                if (income > threshold)
                {
                    var basis = rule.Surcharge.Base == TaxRulePolicy.OnTax ? tax : income - threshold;
                    var surcharge = PayRounding.Internal(rate * basis);
                    tax += surcharge;
                    steps.Add(Invariant($"{label}surcharge: income {income} above {threshold}: {rate} x {basis} = {surcharge}; tax {tax}"));
                }
                else
                {
                    steps.Add(Invariant($"{label}surcharge: income {income} not above {threshold}"));
                }
            }

            if (rule.MinimumTaxTable is { } minimumTable)
            {
                if (Table(minimumTable, income, StatutoryTableValues.Slab, StatutoryTableValues.Ceiling) is not { } minimum)
                {
                    return null;
                }

                if (tax < minimum)
                {
                    steps.Add(Invariant($"{label}minimum tax {minimum} above {tax}: {minimum}"));
                    tax = minimum;
                }
            }

            return (income, tax, incomeCredits, taxCredits);
        }

        decimal? Table(string code, decimal at, params string[] kinds)
        {
            if (!tables.TryGetValue(code, out var table))
            {
                problemKey = TableMissing;
                steps.Add(Invariant($"table {code} has no version in force"));
                return null;
            }

            var (value, text, problem) = StatutoryTableValues.At(table, at, kinds);
            steps.Add(text);
            problemKey = problem;
            return value;
        }

        // S1.54c G3 (CR-126 S1.54c detail c, d): the least of the verified amount, the cap table and every limit, when the income condition is met.
        decimal? Allowed(TaxCreditRule credit, decimal at)
        {
            var kinds = f.Credits.Where(c => c.Kind == credit.Kind).ToList();
            var verified = kinds.Sum(c => c.Verified);
            if (verified <= 0m)
            {
                return 0m;
            }

            if (credit.IncomeLimit is { } condition)
            {
                if (Table(condition.Table, at, StatutoryTableValues.Ceiling) is not { } limit)
                {
                    return null;
                }

                var met = condition.Comparison == TaxIncomeLimit.AtMost ? at <= limit : at < limit;
                if (!met)
                {
                    steps.Add(Invariant($"credit {credit.Kind}: income {at} not {(condition.Comparison == TaxIncomeLimit.AtMost ? "at most" : "below")} {limit}: nil"));
                    return 0m;
                }
            }

            if (credit.CapTable is null && credit.Limits is not { Count: > 0 })
            {
                steps.Add(Invariant($"credit {credit.Kind}: verified {verified}, no cap"));
                return verified;
            }

            var allowed = verified;
            var why = new List<string>();
            decimal? capValue = null;
            if (credit.CapTable is { } capTable)
            {
                if (Table(capTable, at, StatutoryTableValues.Slab, StatutoryTableValues.Ceiling) is not { } cap)
                {
                    return null;
                }

                capValue = cap;
                allowed = Math.Min(allowed, Math.Max(0m, cap));
                why.Add(Invariant($"cap {cap}"));
            }

            var units = kinds.Any(c => c.Units is not null) ? kinds.Sum(c => c.Units ?? 0) : (int?)null;
            foreach (var limit in credit.Limits ?? [])
            {
                decimal value;
                switch (limit.Method)
                {
                    case TaxLimits.Fixed:
                        if (Table(limit.Table, at, StatutoryTableValues.Ceiling) is not { } amount)
                        {
                            return null;
                        }

                        value = amount;
                        why.Add(Invariant($"fixed {amount}"));
                        break;
                    case TaxLimits.PerUnit:
                        if (Table(limit.Table, at, StatutoryTableValues.Ceiling) is not { } each)
                        {
                            return null;
                        }

                        value = PayRounding.Internal(each * (units ?? 0));
                        why.Add(units is null ? Invariant($"per unit {each} x no count declared = 0") : Invariant($"per unit {each} x {units} = {value}"));
                        break;
                    default:
                        if (Table(limit.Table, at, StatutoryTableValues.Rate) is not { } rate)
                        {
                            return null;
                        }

                        var of = limit.Method == TaxLimits.PercentOfIncome ? at : verified;
                        value = PayRounding.Internal(rate * of);
                        why.Add(Invariant($"{rate} x {(limit.Method == TaxLimits.PercentOfIncome ? "income" : "claim")} {of} = {value}"));
                        break;
                }

                allowed = Math.Min(allowed, Math.Max(0m, value));
            }

            // Without further limits the step reads as before S1.54c, so an unchanged snapshot gives the same trace (review S1.54c finding 4).
            steps.Add(credit.Limits is { Count: > 0 }
                ? Invariant($"credit {credit.Kind}: verified {verified}, least of {string.Join(", ", why)}: {allowed}")
                : Invariant($"credit {credit.Kind}: verified {verified}, cap {capValue}: {allowed}"));
            return allowed;
        }

        // S1.54c G2: the first exemption whose item a line belongs to (a flag it carries, or its irregular kind).
        int? Item(IEnumerable<string> flags, string? kind)
        {
            if (exemptions.Count == 0)
            {
                return null;
            }

            var set = flags as IReadOnlyCollection<string> ?? flags.ToList();
            for (var i = 0; i < exemptions.Count; i++)
            {
                var e = exemptions[i];
                if ((e.Flag is { } flag && set.Contains(flag, StringComparer.Ordinal)) || (e.IrregularKind is { } k && k == kind))
                {
                    return i;
                }
            }

            return null;
        }

        // S1.54c G2: the exempt part of one item for the year (with the projection of its regular pay) and to date: the least of the item and every limit, never below zero.
        (decimal Annual, decimal ToDate)? Exempt(int i)
        {
            var e = exemptions[i];
            var toDate = itemEarlier[i] + itemThis[i];
            var annual = toDate + (offCycle ? 0m : TaxProjection.Projected(rule.Projection, itemThisRegular[i], itemEarlierRegular[i], f.PeriodsPaid, left));
            if (toDate == 0m && annual == 0m)
            {
                return (0m, 0m); // nothing of the item this year: no table is read
            }

            decimal leastAnnual = annual, leastToDate = toDate;
            var why = new List<string>();
            foreach (var limit in e.ExemptUpTo)
            {
                decimal a, t;
                if (limit.Method == TaxLimits.Fixed)
                {
                    if (Table(limit.Table, annual, StatutoryTableValues.Ceiling) is not { } amount)
                    {
                        return null;
                    }

                    (a, t) = (amount, amount);
                    why.Add(Invariant($"fixed {amount}"));
                }
                else
                {
                    if (Table(limit.Table, annual, StatutoryTableValues.Rate) is not { } rate)
                    {
                        return null;
                    }

                    var (ofAnnual, ofToDate) = limit.Method == TaxLimits.PercentOfBase ? BaseOf(limit.Base ?? []) : (annual, toDate);
                    (a, t) = (PayRounding.Internal(rate * ofAnnual), PayRounding.Internal(rate * ofToDate));
                    why.Add(limit.Method == TaxLimits.PercentOfBase
                        ? Invariant($"{rate} x base ({string.Join(", ", limit.Base ?? [])}) {ofAnnual} = {a} (to date {ofToDate}: {t})")
                        : Invariant($"{rate} x item {annual} = {a} (to date {t})"));
                }

                leastAnnual = Math.Min(leastAnnual, a);
                leastToDate = Math.Min(leastToDate, t);
            }

            var exemptYear = Math.Max(0m, leastAnnual);
            var exemptNow = Math.Max(0m, leastToDate);
            steps.Add(Invariant($"exemption {e.Code} ({(e.Flag is null ? "irregular kind " + e.IrregularKind : "flag " + e.Flag)}): item to date {toDate}, for the year {annual}; least of item, {string.Join(", ", why)}: exempt {exemptYear} for the year, {exemptNow} to date"));
            return (exemptYear, exemptNow);
        }

        // S1.54c G2: a base by flags, for the year (with the projection of its regular pay) and to date: earnings and reimbursements added, deductions taken off.
        (decimal Annual, decimal ToDate) BaseOf(IReadOnlyList<string> baseFlags)
        {
            static decimal KindSign(string kind) => kind is "earning" or "reimbursement" ? 1m : kind == "deduction" ? -1m : 0m;
            decimal now = 0m, nowRegular = 0m, before = 0m, beforeRegular = 0m;
            foreach (var line in lines.Where(l => baseFlags.Any(b => l.Flags.TryGetValue(b, out var on) && on)))
            {
                var v = KindSign(line.Kind) * line.Amount;
                now += v;
                var arrears = line.PeriodStart is { } ps && (ps < yearStart || (periodStart is { } start && ps < start));
                nowRegular += line.TaxTreatment is null && !arrears ? v : 0m;
            }

            foreach (var y in f.YearToDate.Where(y => baseFlags.Any(b => y.Flags.Contains(b, StringComparer.Ordinal))))
            {
                var v = KindSign(y.Kind) * y.Amount;
                before += v;
                beforeRegular += y.IrregularKind is null && !y.EarlierYear && !y.Arrears ? v : 0m;
            }

            var toDate = before + now;
            return (toDate + (offCycle ? 0m : TaxProjection.Projected(rule.Projection, nowRegular, beforeRegular, f.PeriodsPaid, left)), toDate);
        }
    }

    /// <summary>+1 when a flag is in the include list, -1 when in the subtract list, 0 when in neither or in the exclude list.</summary>
    public static int Sign(TaxRule rule, IEnumerable<string> flags)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var set = flags.ToHashSet(StringComparer.Ordinal);
        if (rule.Exclude.Any(set.Contains))
        {
            return 0;
        }

        return rule.Include.Any(set.Contains) ? 1 : rule.Subtract.Any(set.Contains) ? -1 : 0;
    }

    /// <summary>Rounds to a multiple of the unit: <c>half_up</c> (half away from zero), <c>half_even</c>, <c>up</c> (towards plus infinity), <c>down</c> (towards minus infinity).</summary>
    public static decimal Round(decimal value, decimal unit, string mode)
    {
        var how = mode switch
        {
            "half_even" => MidpointRounding.ToEven,
            "up" => MidpointRounding.ToPositiveInfinity,
            "down" => MidpointRounding.ToNegativeInfinity,
            _ => MidpointRounding.AwayFromZero,
        };
        return decimal.Round(value / unit, 0, how) * unit;
    }

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
