using System.Text.Json;
using Erp.Hrm.Application.Reports;

namespace Erp.Hrm.Infrastructure.Reports.Executive;

/// <summary>The report and permissions that list the people behind an executive figure (the individual level, FR-HRM-WSP-28): offered only to a caller holding every permission.</summary>
public sealed record ExecutiveIndividual(string Report, IReadOnlyList<string> Permissions);

/// <summary>
/// One executive indicator as data (slice S1.69c item 12, finding 4; R-1391): its code, the text keys of its name and definition, the evaluator that works it out (<see cref="Source"/> and
/// <see cref="Measure"/>), its unit, the values it shows and the rates made of them, the levels it drills to, the report of its individuals, the licence key, the field class it needs, whether
/// the phone may keep it offline, the breakdown the tile shows, whether it covers a period, and the requirement it answers. The dashboard and the definitions page read the same entry.
/// </summary>
public sealed record ExecutiveIndicator(
    string Code, string NameKey, string DefinitionKey, string Source, string Measure, string Unit, IReadOnlyList<string> Values, IReadOnlyDictionary<string, IReadOnlyList<string>> Rates,
    IReadOnlyList<string> Levels, ExecutiveIndividual? Individual, string Licence, string? FieldClass, bool Cacheable, string? TileLevel, bool Period, string Requirement);

/// <summary>
/// The registry of executive indicators (embedded <c>Access/executive-indicators.json</c>; slice S1.69c item 12). Read once; an entry that names an evaluator the service does not have, a level
/// that does not exist, a rate of a value it does not show or a cacheable salary figure stops the host from starting, so a definition can never describe a figure nobody calculates.
/// </summary>
public sealed class ExecutiveIndicatorRegistry
{
    /// <summary>The evaluators of <c>ExecutiveIndicatorService</c>, as (source, measure); the service dispatches on exactly these pairs (test <c>ExecutiveRegistryTests</c>).</summary>
    public static IReadOnlySet<(string Source, string Measure)> Evaluators { get; } = new HashSet<(string, string)>
    {
        ("hr.employees", "headcount"),
        ("hr.employees", "distribution"),
        ("hr.status", "active_inactive"),
        ("hr.trend", "monthly_series"),
        ("attendance.today", "classification"),
        ("attendance.monthly", "absence_late"),
        ("leave.balances", "utilisation"),
        ("tasks.assignments", "completion"),
        ("field.activity", "field_days_events"),
        ("pay.results", "pay_totals"),
    };

    public ExecutiveIndicatorRegistry(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var list = new List<ExecutiveIndicator>();
        foreach (var e in doc.RootElement.GetProperty("indicators").EnumerateArray())
        {
            var values = Strings(e, "values");
            var rates = e.TryGetProperty("rates", out var r)
                ? r.EnumerateObject().ToDictionary(p => p.Name, p => (IReadOnlyList<string>)[.. p.Value.EnumerateArray().Select(x => x.GetString()!)], StringComparer.Ordinal)
                : [];
            var individual = e.TryGetProperty("individual", out var i) ? new ExecutiveIndividual(Text(i, "report"), Strings(i, "permissions")) : null;
            var entry = new ExecutiveIndicator(
                Text(e, "code"), Text(e, "nameKey"), Text(e, "definitionKey"), Text(e, "source"), Text(e, "measure"), Text(e, "unit"), values, rates, Strings(e, "levels"), individual,
                Text(e, "licence"), e.TryGetProperty("fieldClass", out var fc) ? fc.GetString() : null, e.GetProperty("cacheable").GetBoolean(),
                e.TryGetProperty("tileLevel", out var tl) ? tl.GetString() : null, e.TryGetProperty("period", out var pe) && pe.GetBoolean(), Text(e, "requirement"));
            Check(entry, list);
            list.Add(entry);
        }

        Indicators = list;
    }

    /// <summary>The field class of pay figures (field security's salary class).</summary>
    public const string SalaryClass = "salary";

    /// <summary>The evaluators whose figures are pay amounts.</summary>
    private static readonly HashSet<(string, string)> PayEvaluators = [("pay.results", "pay_totals")];

    public IReadOnlyList<ExecutiveIndicator> Indicators { get; }

    public ExecutiveIndicator? Find(string code) => Indicators.FirstOrDefault(x => x.Code == code);

    private static void Check(ExecutiveIndicator e, List<ExecutiveIndicator> before)
    {
        void Fail(string why) => throw new InvalidOperationException($"Executive indicator {e.Code}: {why}");
        if (before.Exists(x => x.Code == e.Code))
        {
            Fail("listed twice.");
        }

        if (!Evaluators.Contains((e.Source, e.Measure)))
        {
            Fail($"no evaluator for {e.Source}/{e.Measure}.");
        }

        if (e.Levels.Any(l => !ExecutiveLevels.Aggregated.Contains(l)) || (e.TileLevel is { } t && !e.Levels.Contains(t)))
        {
            Fail("a level is not department, location or region.");
        }

        if (e.Rates.Values.Any(parts => parts.Count != 2 || parts.Any(p => !e.Values.Contains(p))))
        {
            Fail("a rate is not the share of two of its values.");
        }

        // The pay figure is always of the salary class, and only the salary class is known here (review L2, R-1401): a missing or misspelt class never starts up.
        if (e.FieldClass is not null && e.FieldClass != SalaryClass)
        {
            Fail($"field class {e.FieldClass} is not known.");
        }

        if (PayEvaluators.Contains((e.Source, e.Measure)) && e.FieldClass != SalaryClass)
        {
            Fail("a pay figure must name the salary field class.");
        }

        if (e.FieldClass is not null && e.Cacheable)
        {
            Fail("a figure of a field class is never kept offline.");
        }

        if (e.Individual is { Permissions.Count: 0 })
        {
            Fail("the individual level names no permission.");
        }

        if (!e.NameKey.StartsWith("reports.exec.", StringComparison.Ordinal) || !e.DefinitionKey.StartsWith("reports.exec.", StringComparison.Ordinal))
        {
            Fail("texts are keys under reports.exec.");
        }
    }

    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new InvalidOperationException($"Executive indicator has no {name}.");

    private static List<string> Strings(JsonElement e, string name) => [.. e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];
}
