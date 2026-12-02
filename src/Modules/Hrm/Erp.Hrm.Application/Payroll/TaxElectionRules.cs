using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// S1.54d G11 (CR-126 S1.54d detail c): the elections a <c>tax_rule</c> offers. Both parts are optional; without them no election is applied (current-year slabs, the
/// rule's irregular-payment treatments as before).
/// <list type="bullet">
/// <item><see cref="ArrearsOfEarlierYears"/>: arrears that relate to an earlier tax year are taxed at the rates of the year they relate to: for each such year, the slab
/// table version in force on that year's first day read at the year's recorded taxable income with the arrears and without them; the difference is taken whole in this
/// period, kept out of the slab income;</item>
/// <item><see cref="LossOfEmployment"/>: payments of the listed irregular kinds (compensation for loss of employment) are taxed at the average rate of the
/// <see cref="TaxLossElectionRule.PrecedingYears"/> preceding tax years, worked out from the recorded taxable income and tax of each year by
/// <see cref="TaxLossElectionRule.Method"/>.</item>
/// </list>
/// Which payments may be elected and how many years count is the law's choice: it is rule data an admin changes; nothing is in this code (AS-4).
/// </summary>
public sealed record TaxElectionsRule(TaxArrearsElectionRule? ArrearsOfEarlierYears, TaxLossElectionRule? LossOfEmployment);

/// <summary>The arrears election (no parameter: the dated slab tables of the rule decide).</summary>
public sealed record TaxArrearsElectionRule;

/// <summary>The loss-of-employment election: the irregular kinds it covers, the number of preceding tax years and the averaging method.</summary>
public sealed record TaxLossElectionRule(IReadOnlyList<string> Kinds, int PrecedingYears, string Method);

/// <summary>
/// S1.54d G12 (CR-126 S1.54d detail d): the taxpayer class test of a rule. The salary share is the expected annual salary over the salary plus the verified other income
/// the employee declared (declaration kinds <see cref="OtherIncomeKinds"/>); the class is <see cref="SalariedClass"/> when the share is above (or at least) the rate of
/// <see cref="ThresholdTable"/>, else <see cref="OtherClass"/>; each class's slab table is named in <see cref="SlabTables"/> (a class without one makes the employee
/// incomplete). The class is recorded with its inputs (<c>hrm.taxpayer_class_records</c>) and the calculation reads the record, never a silent guess.
/// </summary>
public sealed record TaxpayerClassRule(IReadOnlyList<string> OtherIncomeKinds, string SalariedClass, string OtherClass, string ThresholdTable, string Comparison, IReadOnlyList<TaxClassSlab> SlabTables)
{
    /// <summary>The slab table of a class, or null when the rule names none for it.</summary>
    public string? SlabOf(string classCode) => SlabTables.FirstOrDefault(s => s.Class == classCode)?.Table;
}

/// <summary>A class and its slab table.</summary>
public sealed record TaxClassSlab(string Class, string Table);

/// <summary>An election as the tax calculator freezes it: its id, kind and the verified figures of the earlier years, with the slab table version of each year (arrears).</summary>
public sealed record TaxElectionFrozen(Guid ElectionId, string Kind, IReadOnlyList<TaxElectionYearFrozen> Years);

/// <summary>One earlier year of a frozen election: its recorded taxable income and tax, and (arrears election) the slab table version in force on that year's first day.</summary>
public sealed record TaxElectionYearFrozen(int TaxYear, decimal TaxableIncome, decimal? Tax, SnapshotTable? Slab);

/// <summary>The class record the calculator froze: the record, the class and why it was decided.</summary>
public sealed record TaxClassFrozen(Guid RecordId, string ClassCode, string Basis);

/// <summary>The names, checks and pure arithmetic of elections and the taxpayer class (S1.54d G11, G12). No number of any law is here.</summary>
public static class TaxElections
{
    public const string ArrearsEarlierYears = "arrears_earlier_years";
    public const string LossOfEmployment = "loss_of_employment";
    public static readonly string[] Kinds = [ArrearsEarlierYears, LossOfEmployment];

    public const string Recorded = "recorded";
    public const string Verified = "verified";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";

    /// <summary>The mean of each year's average rate (tax over taxable income of the year).</summary>
    public const string MeanOfRates = "mean_of_rates";

    /// <summary>The years' tax added up over the years' taxable income added up.</summary>
    public const string TotalTaxOverIncome = "total_tax_over_income";
    public static readonly string[] Methods = [MeanOfRates, TotalTaxOverIncome];

    public const string Above = "above";
    public const string AtLeast = "at_least";
    public static readonly string[] Comparisons = [Above, AtLeast];

    public const string BasisYearStart = "year_start";
    public const string BasisDeclaration = "declaration";
    public const string BasisManual = "manual";

    public const string OwnerType = "hrm.tax_elections";

    private const string E = "errors.hrm.pay.tax.election.";
    public const string NotOffered = E + "not_offered";
    public const string YearsMissing = E + "years_missing";
    public const string YearNotEarlier = E + "year_not_earlier";
    public const string YearRepeated = E + "year_repeated";
    public const string TaxRequired = E + "tax_required";
    public const string AmountInvalid = E + "amount_invalid";
    public const string ProofRequired = E + "proof_required";
    public const string ProofUnknown = E + "proof_unknown";
    public const string Exists = E + "exists";
    public const string NotRecorded = E + "not_recorded";
    public const string Own = E + "own";
    public const string ReasonRequired = E + "reason_required";
    public const string DecisionInvalid = E + "decision_invalid";
    public const string KindInvalid = E + "kind_invalid";
    public const string NoRule = E + "no_rule";
    public const string AmountsHidden = E + "amounts_hidden";

    private const string C = "errors.hrm.pay.tax.class.";
    public const string NoClassTest = C + "no_test";
    public const string ThresholdMissing = C + "threshold_missing";
    public const string SalaryMissing = C + "salary_missing";

    private const string R = "errors.hrm.pay.tax.rule.";
    public const string ElectionKindUnknown = R + "election_kind_unknown";
    public const string ElectionKindRepeated = R + "election_kind_repeated";
    public const string ClassRepeated = R + "class_repeated";
    public const string ClassSlabMissing = R + "class_slab_missing";
    public const string OtherIncomeIsCredit = R + "other_income_is_credit";
    public const string ClassesSame = R + "classes_same";

    /// <summary>Every refusal key of the election and class services (kept in step with the localization files by a unit test).</summary>
    public static IReadOnlyList<string> ServiceKeys { get; } =
        [NotOffered, YearsMissing, YearNotEarlier, YearRepeated, TaxRequired, AmountInvalid, ProofRequired, ProofUnknown, Exists, NotRecorded, Own, ReasonRequired,
         DecisionInvalid, KindInvalid, NoRule, AmountsHidden, NoClassTest, ThresholdMissing, SalaryMissing];

    /// <summary>Every key the rule check adds for elections and the class test.</summary>
    public static IReadOnlyList<string> CheckKeys { get; } = [ElectionKindUnknown, ElectionKindRepeated, ClassRepeated, ClassSlabMissing, OtherIncomeIsCredit, ClassesSame];

    /// <summary>The elections part of a rule's parameters (null when absent).</summary>
    public static TaxElectionsRule? ReadElections(JsonElement p)
    {
        if (!p.TryGetProperty("elections", out var e) || e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var arrears = e.TryGetProperty("arrearsOfEarlierYears", out var a) && a.ValueKind == JsonValueKind.Object ? new TaxArrearsElectionRule() : null;
        TaxLossElectionRule? loss = null;
        if (e.TryGetProperty("lossOfEmployment", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            loss = new TaxLossElectionRule([.. l.GetProperty("kinds").EnumerateArray().Select(k => k.GetString()!)], l.GetProperty("precedingYears").GetInt32(), l.GetProperty("method").GetString()!);
        }

        return new TaxElectionsRule(arrears, loss);
    }

    /// <summary>The class part of a rule's parameters (null when absent).</summary>
    public static TaxpayerClassRule? ReadClass(JsonElement p)
    {
        if (!p.TryGetProperty("taxpayerClass", out var c) || c.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new TaxpayerClassRule(
            [.. c.GetProperty("otherIncomeKinds").EnumerateArray().Select(k => k.GetString()!)],
            c.GetProperty("salariedClass").GetString()!,
            c.GetProperty("otherClass").GetString()!,
            c.GetProperty("thresholdTable").GetString()!,
            c.GetProperty("comparison").GetString()!,
            [.. c.GetProperty("slabTables").EnumerateArray().Select(s => new TaxClassSlab(s.GetProperty("class").GetString()!, s.GetProperty("table").GetString()!))]);
    }

    /// <summary>
    /// What the schema cannot say: a loss-of-employment kind once and named by the rule's irregular payments; each class's slab table once; the salaried and the other
    /// class differ and the salaried class has a slab table (the other class may wait for its table, R-506: a person recorded in it is then stopped at calculation with
    /// <c>class_no_table</c>, never taxed by a guess; review S1.54d finding 9); an other-income kind is not a credit kind (it never reduces the tax).
    /// </summary>
    public static void Check(JsonElement p, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        static string? Text(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static List<string> Strings(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
                : [];

        if (p.TryGetProperty("elections", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("lossOfEmployment", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            var named = p.TryGetProperty("irregularPayments", out var ir) && ir.ValueKind == JsonValueKind.Object && ir.TryGetProperty("kinds", out var ks) && ks.ValueKind == JsonValueKind.Array
                ? ks.EnumerateArray().Select(k => Text(k, "kind")).Where(k => k is not null).Select(k => k!).ToHashSet(StringComparer.Ordinal)
                : [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var i = 0;
            foreach (var kind in Strings(l, "kinds"))
            {
                var path = string.Create(CultureInfo.InvariantCulture, $"elections.lossOfEmployment.kinds[{i++}]");
                if (!seen.Add(kind))
                {
                    errors[path] = [ElectionKindRepeated];
                }
                else if (!named.Contains(kind))
                {
                    errors[path] = [ElectionKindUnknown];
                }
            }
        }

        if (p.TryGetProperty("taxpayerClass", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            var classes = new HashSet<string>(StringComparer.Ordinal);
            var i = 0;
            if (c.TryGetProperty("slabTables", out var st) && st.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in st.EnumerateArray())
                {
                    if (Text(s, "class") is { } cls && !classes.Add(cls))
                    {
                        errors[string.Create(CultureInfo.InvariantCulture, $"taxpayerClass.slabTables[{i}].class")] = [ClassRepeated];
                    }

                    i++;
                }
            }

            var salaried = Text(c, "salariedClass");
            var other = Text(c, "otherClass");
            if (salaried is not null && salaried == other)
            {
                errors["taxpayerClass.otherClass"] = [ClassesSame];
            }

            if (salaried is not null && !classes.Contains(salaried))
            {
                errors["taxpayerClass.salariedClass"] = [ClassSlabMissing];
            }

            var credits = p.TryGetProperty("credits", out var cr) && cr.ValueKind == JsonValueKind.Array
                ? cr.EnumerateArray().Select(x => Text(x, "kind")).Where(k => k is not null).Select(k => k!).ToHashSet(StringComparer.Ordinal)
                : [];
            var n = 0;
            foreach (var kind in Strings(c, "otherIncomeKinds"))
            {
                if (credits.Contains(kind))
                {
                    errors[string.Create(CultureInfo.InvariantCulture, $"taxpayerClass.otherIncomeKinds[{n}]")] = [OtherIncomeIsCredit];
                }

                n++;
            }
        }
    }

    /// <summary>The tax year of a day for a tax year starting in <paramref name="startMonth"/> (tax year 2026 starts on the first day of that month of 2026).</summary>
    public static int TaxYearOf(DateOnly day, int startMonth) => day.Month >= startMonth ? day.Year : day.Year - 1;

    /// <summary>
    /// The class of the test: the salary share (salary over salary plus other income; 1 when both are nil) compared with the threshold. Worked example (fictional
    /// TEST threshold 0.75): salary 1,200,000 and other income 300,000 give 0.8, above 0.75: salaried; other income 500,000 gives 0.7058823529: the other class.
    /// </summary>
    public static (string Class, decimal Share) Classify(TaxpayerClassRule rule, decimal salary, decimal other, decimal threshold)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var total = salary + other;
        var share = total <= 0m ? 1m : decimal.Round(salary / total, 10, MidpointRounding.AwayFromZero);
        var salaried = rule.Comparison == AtLeast ? share >= threshold : share > threshold;
        return (salaried ? rule.SalariedClass : rule.OtherClass, share);
    }

    /// <summary>
    /// The average rate of a loss-of-employment election from the earlier years' figures (ten places). <see cref="MeanOfRates"/>: the mean of each year's tax over its
    /// taxable income (a year without income counts as rate nil); <see cref="TotalTaxOverIncome"/>: the years' tax over their income added up. Worked example (fictional):
    /// years 100,000 tax on 1,000,000 and 300,000 on 2,000,000: mean of 0.1 and 0.15 = 0.125; total 400,000 / 3,000,000 = 0.1333333333.
    /// </summary>
    public static decimal AverageRate(string method, IReadOnlyList<(decimal Income, decimal Tax)> years)
    {
        ArgumentNullException.ThrowIfNull(years);
        if (years.Count == 0)
        {
            return 0m;
        }

        if (method == TotalTaxOverIncome)
        {
            var income = years.Sum(y => y.Income);
            return income <= 0m ? 0m : decimal.Round(years.Sum(y => y.Tax) / income, 10, MidpointRounding.AwayFromZero);
        }

        var sum = years.Sum(y => y.Income <= 0m ? 0m : y.Tax / y.Income);
        return decimal.Round(sum / years.Count, 10, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The earlier years an election needs: the loss-of-employment election the <c>precedingYears</c> years before its tax year (each with its tax); the arrears election
    /// at least one year before its tax year (income only). Null when the figures fit; else the field and its key.
    /// </summary>
    public static (string Field, string Key)? CheckYears(string kind, int taxYear, IReadOnlyList<(int TaxYear, decimal? Income, decimal? Tax)> years, TaxElectionsRule? rule)
    {
        ArgumentNullException.ThrowIfNull(years);
        if (!Kinds.Contains(kind))
        {
            return ("kind", KindInvalid);
        }

        if (rule is null || (kind == ArrearsEarlierYears ? rule.ArrearsOfEarlierYears is null : rule.LossOfEmployment is null))
        {
            return ("kind", NotOffered);
        }

        if (years.Count == 0)
        {
            return ("years", YearsMissing);
        }

        var seen = new HashSet<int>();
        for (var i = 0; i < years.Count; i++)
        {
            var y = years[i];
            var path = string.Create(CultureInfo.InvariantCulture, $"years[{i}]");
            if (y.TaxYear >= taxYear || y.TaxYear < 1900)
            {
                return (path + ".taxYear", YearNotEarlier);
            }

            if (!seen.Add(y.TaxYear))
            {
                return (path + ".taxYear", YearRepeated);
            }

            if (y.Income is not { } income || income < 0m || decimal.Round(income, 4) != income || income > 999_999_999_999_999m)
            {
                return (path + ".taxableIncome", AmountInvalid);
            }

            if (kind == LossOfEmployment && y.Tax is null)
            {
                return (path + ".tax", TaxRequired);
            }

            if (y.Tax is { } tax && (tax < 0m || decimal.Round(tax, 4) != tax || tax > 999_999_999_999_999m))
            {
                return (path + ".tax", AmountInvalid);
            }
        }

        if (kind == LossOfEmployment)
        {
            var n = rule.LossOfEmployment!.PrecedingYears;
            if (Enumerable.Range(taxYear - n, n).Any(year => !seen.Contains(year)) || seen.Count != n)
            {
                return ("years", YearsMissing);
            }
        }

        return null;
    }
}
