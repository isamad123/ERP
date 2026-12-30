using Erp.Kernel.Contracts.Documents;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The salary a letter can state (G9, CR-235, R-3300; FR-HRM-DOC-04, -08). Every field is salary class, also a date or a name: a letter that states no salary keeps none of them. A list field is found in a template by its
/// last word alone, so <c>pay_name</c> and <c>pay_amount</c> are words no other field has.
/// </summary>
public static class SalaryLetterCatalog
{
    public const string Prefix = "salary.";

    public const string Gross = Prefix + "gross";
    public const string Currency = Prefix + "currency";
    public const string Frequency = Prefix + "frequency";
    public const string From = Prefix + "from";
    public const string Parts = Prefix + "parts";
    public const string Variable = Prefix + "variable_parts";
    public const string RaiseGross = Prefix + "raise_gross";
    public const string RaiseCurrency = Prefix + "raise_currency";
    public const string RaiseFrom = Prefix + "raise_from";
    public const string PreviousGross = Prefix + "previous_gross";
    public const string PreviousCurrency = Prefix + "previous_currency";
    public const string RaiseBy = Prefix + "raise_by";
    public const string PartName = "pay_name";
    public const string PartAmount = "pay_amount";

    public static IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new(Gross, "money", TemplateFieldClasses.Salary),
        new(Currency, "text", TemplateFieldClasses.Salary),
        new(Frequency, "text", TemplateFieldClasses.Salary),
        new(From, "date", TemplateFieldClasses.Salary),
        new($"{Parts}[].{PartName}", "text", TemplateFieldClasses.Salary),
        new($"{Parts}[].{PartAmount}", "money", TemplateFieldClasses.Salary),
        new(Variable, "text", TemplateFieldClasses.Salary),
        new(RaiseGross, "money", TemplateFieldClasses.Salary),
        new(RaiseCurrency, "text", TemplateFieldClasses.Salary),
        new(RaiseFrom, "date", TemplateFieldClasses.Salary),
        new(PreviousGross, "money", TemplateFieldClasses.Salary),
        new(PreviousCurrency, "text", TemplateFieldClasses.Salary),
        new(RaiseBy, "money", TemplateFieldClasses.Salary),
    ];

    /// <summary>The fields beside the figures: without one of the figures a letter states no salary.</summary>
    public static bool IsBeside(string path) => path is Currency or Frequency or From or Parts or Variable or RaiseCurrency or RaiseFrom or PreviousCurrency;

    /// <summary>The fields that tell of a raise.</summary>
    public static bool IsRaise(string path) => path is RaiseGross or RaiseCurrency or RaiseFrom or PreviousGross or PreviousCurrency or RaiseBy;
}

/// <summary>One component of a salary arrangement (of any kind: a percentage may be taken of a deduction too): the method in force, and the amount or percentage agreed (the structure's own when the person has none).
/// <c>Evaluation</c> is its place in the structure's order of evaluation (the code decides between two of the same place, as in the payroll engine), <c>Order</c> its place on the payslip.</summary>
public sealed record SalaryPart(Guid ComponentId, string Code, string Name, bool IsEarning, int Evaluation, int Order, string Method, IReadOnlyList<Guid> Bases, bool Statutory, decimal? Amount, decimal? Percent);

/// <summary>What the arrangement comes to: the parts with an amount, their sum, and the names of the parts that are worked out each period.</summary>
/// <param name="Gross">Null when no earning has an amount of its own.</param>
/// <param name="Parts">Name and amount of each part that has one, in the order of the payslip.</param>
/// <param name="Variable">The names of the parts that are worked out each period.</param>
public sealed record StatedSalary(decimal? Gross, IReadOnlyList<(string Name, decimal Amount)> Parts, IReadOnlyList<string> Variable);

/// <summary>
/// The salary of a letter from the agreed arrangement (G9, R-3300, R-3519), pure and worked out as <see cref="PayEngine"/> works out a whole period: in the structure's order of evaluation, a fixed part without an amount
/// and a percentage without a value are nothing, and so is a base that is not in the arrangement or comes later. What is nothing is neither counted nor named: the person does not get it. Only what each period decides
/// (hours, days, formulas, tables, amounts entered by hand, statutory parts, and a percentage of one of them) is not known here: it is named and never estimated.
/// Each part is rounded as a line of the payslip before the parts are added up, so the total is the sum of what is printed under it and of what is paid.
/// </summary>
public static class SalaryLetterRules
{
    public static StatedSalary Of(IReadOnlyCollection<SalaryPart> parts, int decimals, MidpointRounding mode)
    {
        var values = Values(parts);
        var earnings = parts.Where(p => p.IsEarning).OrderBy(p => p.Order).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        var amounts = earnings.Select(p => (p.Name, Amount: PayRounding.Line(values[p.ComponentId] ?? 0m, decimals, mode))).Where(p => p.Amount != 0m).ToList();
        return new StatedSalary(amounts.Count == 0 ? null : amounts.Sum(a => a.Amount), amounts, [.. earnings.Where(p => values[p.ComponentId] is null || p.Method == "manual").Select(p => p.Name)]);
    }

    /// <summary>What each part comes to in a whole period, before it is rounded: null for what each period decides. Also what the allowance report reads (G29, R-3938).</summary>
    public static Dictionary<Guid, decimal?> Values(IReadOnlyCollection<SalaryPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var values = parts.Where(p => p.Statutory).ToDictionary(p => p.ComponentId, _ => (decimal?)null);
        foreach (var part in parts.Where(p => !p.Statutory).OrderBy(p => p.Evaluation).ThenBy(p => p.Code, StringComparer.Ordinal))
        {
            values[part.ComponentId] = part.Method switch
            {
                "fixed" => part.Amount ?? 0m,
                "manual" => 0m, // what a percentage of it is worked out from: the engine adds the amount of the period later
                "percent_of" => PercentOf(part, values),
                _ => null,
            };
        }

        return values;
    }

    private static decimal? PercentOf(SalaryPart part, Dictionary<Guid, decimal?> values)
    {
        if (part.Percent is null or 0m)
        {
            return 0m;
        }

        var bases = part.Bases.Select(b => values.TryGetValue(b, out var value) ? value : 0m).ToList();
        return bases.Contains(null) ? null : PayRounding.Internal(PayRounding.Internal(part.Percent.Value * bases.Sum(b => b!.Value)) / 100m);
    }

    /// <summary>The difference of a raise: null when a side is unknown, or the two are agreed in different currencies (never converted).</summary>
    public static decimal? RaiseBy(decimal? before, string? beforeCurrency, decimal? after, string? afterCurrency) =>
        before is { } b && after is { } a && string.Equals(beforeCurrency, afterCurrency, StringComparison.Ordinal) ? a - b : null;
}
