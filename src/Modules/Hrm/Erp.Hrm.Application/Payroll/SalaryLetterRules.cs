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
}

/// <summary>One earning of a salary arrangement: its component with the method in force, and the amount or percentage agreed (the structure's own when the person has none).</summary>
public sealed record SalaryPart(Guid ComponentId, string Name, int Order, string Method, IReadOnlyList<Guid> Bases, bool Statutory, decimal? Amount, decimal? Percent);

/// <summary>What the arrangement comes to: the parts with an amount, their sum, and the names of the parts that are worked out each period.</summary>
/// <param name="Gross">Null when no part has an amount of its own.</param>
/// <param name="Parts">Name and amount of each part that has one, in the order of the payslip.</param>
/// <param name="Variable">The names of the parts that are worked out each period.</param>
public sealed record StatedSalary(decimal? Gross, IReadOnlyList<(string Name, decimal Amount)> Parts, IReadOnlyList<string> Variable);

/// <summary>
/// The salary of a letter from the agreed earnings (G9, R-3300), pure: a fixed amount counts as it is, a percentage of parts that have an amount as the payroll engine works it out (four places), everything else (hours, days, formulas,
/// tables, statutory parts) is not known before the period is worked, so it is named and never estimated.
/// </summary>
public static class SalaryLetterRules
{
    public static StatedSalary Of(IReadOnlyCollection<SalaryPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var byId = parts.ToDictionary(p => p.ComponentId);
        var known = new Dictionary<Guid, decimal?>();
        decimal? Value(Guid id, int depth)
        {
            if (known.TryGetValue(id, out var done))
            {
                return done;
            }

            if (depth > parts.Count || !byId.TryGetValue(id, out var part) || part.Statutory)
            {
                return null; // a base that is no agreed earning (a deduction, a part of another arrangement) or a circle
            }

            decimal? value = null;
            if (part.Method == "fixed")
            {
                value = part.Amount;
            }
            else if (part is { Method: "percent_of", Percent: { } percent, Bases.Count: > 0 })
            {
                var bases = part.Bases.Select(b => Value(b, depth + 1)).ToList();
                value = bases.Contains(null) ? null : PayRounding.Internal(PayRounding.Internal(percent * bases.Sum(b => b!.Value)) / 100m);
            }

            known[id] = value;
            return value;
        }

        var ordered = parts.OrderBy(p => p.Order).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        var stated = ordered.Select(p => (p.Name, Amount: Value(p.ComponentId, 0))).ToList();
        var amounts = stated.Where(p => p.Amount is > 0m).Select(p => (p.Name, p.Amount!.Value)).ToList();
        return new StatedSalary(amounts.Count == 0 ? null : amounts.Sum(a => a.Value), amounts, [.. stated.Where(p => p.Amount is null).Select(p => p.Name)]);
    }

    /// <summary>The difference of a raise: null when a side is unknown, or the two are agreed in different currencies (never converted).</summary>
    public static decimal? RaiseBy(decimal? before, string? beforeCurrency, decimal? after, string? afterCurrency) =>
        before is { } b && after is { } a && string.Equals(beforeCurrency, afterCurrency, StringComparison.Ordinal) ? a - b : null;
}
