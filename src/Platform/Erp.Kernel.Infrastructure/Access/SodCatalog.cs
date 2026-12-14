using System.Text.Json;
using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>A module's shipped segregation-of-duties suggestions (its embedded <c>Access/sod-rules.json</c>), registered by the API host.</summary>
public sealed record SodSuggestionSource(string Json);

/// <summary>One shipped suggestion as read from a module's file.</summary>
public sealed record SodSuggestion(
    string Code,
    string Module,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    string Severity,
    string Scope,
    string Left,
    string Right);

/// <summary>
/// The shipped suggestions of every module (slice S1.63c Build item 14, R-830): data, never rules in force. Each file is
/// <c>{"module": "hrm", "rules": [{"code", "name": {en, ur}, "description": {en, ur}, "severity", "scope", "left", "right"}]}</c>; a suggestion whose shape the
/// pure checks refuse, or a code used twice, stops the host at start (a shipped file is reviewed with its slice).
/// </summary>
public sealed class SodCatalog
{
    public const string FileName = "sod-rules.json";

    public SodCatalog(IEnumerable<SodSuggestionSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var all = new List<SodSuggestion>();
        foreach (var source in sources)
        {
            all.AddRange(Parse(source.Json));
        }

        var twice = all.GroupBy(s => s.Code, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (twice.Count > 0)
        {
            throw new InvalidOperationException("Segregation-of-duties suggestions with the same code: " + string.Join(", ", twice));
        }

        All = [.. all.OrderBy(s => s.Code, StringComparer.Ordinal)];
    }

    public IReadOnlyList<SodSuggestion> All { get; }

    public SodSuggestion? Find(string code) => All.FirstOrDefault(s => string.Equals(s.Code, code, StringComparison.Ordinal));

    /// <summary>Reads one module's file; the shape of each suggestion is checked here (permission codes are checked against the customer's catalogue when added).</summary>
    public static IReadOnlyList<SodSuggestion> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var module = root.GetProperty("module").GetString() ?? throw new InvalidOperationException("sod-rules.json: module missing");
        var list = new List<SodSuggestion>();
        foreach (var item in root.GetProperty("rules").EnumerateArray())
        {
            var suggestion = new SodSuggestion(
                item.GetProperty("code").GetString() ?? string.Empty,
                module,
                Texts(item.GetProperty("name")),
                Texts(item.GetProperty("description")),
                item.GetProperty("severity").GetString() ?? string.Empty,
                item.GetProperty("scope").GetString() ?? string.Empty,
                item.GetProperty("left").GetString() ?? string.Empty,
                item.GetProperty("right").GetString() ?? string.Empty);
            if (!SodRuleSet.IsRuleCode(suggestion.Code)
                || SodRuleSet.CheckDefinition(suggestion.Severity, suggestion.Scope, suggestion.Left, suggestion.Right, code => code.Split('.').Length >= 3) is not null)
            {
                throw new InvalidOperationException($"sod-rules.json of {module}: suggestion {suggestion.Code} is not valid");
            }

            if (!suggestion.Name.ContainsKey("en") || !suggestion.Name.ContainsKey("ur") || !suggestion.Description.ContainsKey("en") || !suggestion.Description.ContainsKey("ur"))
            {
                throw new InvalidOperationException($"sod-rules.json of {module}: suggestion {suggestion.Code} needs its name and description in English and Urdu");
            }

            list.Add(suggestion);
        }

        return list;
    }

    private static Dictionary<string, string> Texts(JsonElement element) =>
        element.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);

    /// <summary>The kernel's own file (embedded in this assembly).</summary>
    public static string KernelManifest { get; } = Embedded(typeof(SodCatalog).Assembly, "Erp.Kernel.Infrastructure.Access.sod-rules.json");

    public static string Embedded(System.Reflection.Assembly assembly, string name)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
