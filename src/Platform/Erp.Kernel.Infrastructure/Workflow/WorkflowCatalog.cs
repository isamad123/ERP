using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Domain.Workflow;

namespace Erp.Kernel.Infrastructure.Workflow;

/// <summary>
/// A module's workflow manifest <c>&lt;module&gt;.Infrastructure/Access/workflow.json</c> (slice S1.10 build item 1, ruling
/// Q11): the document types it sends for approval with their fields and default routes. Hand-written data, shipped to the
/// migrator with the other access manifests and embedded for the API host.
/// </summary>
public static class WorkflowManifest
{
    public const string FileName = "workflow.json";

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, ReadCommentHandling = JsonCommentHandling.Skip };

    /// <summary>Reads a manifest; its content is checked by <see cref="WorkflowCatalog"/>.</summary>
    public static IReadOnlyList<WorkflowDocumentType> Parse(string json)
    {
        var file = JsonSerializer.Deserialize<ManifestFile>(json, Options) ?? throw new InvalidDataException("empty workflow manifest");
        return [.. file.DocumentTypes.Select(t => new WorkflowDocumentType(
            t.Code ?? string.Empty,
            file.Module ?? string.Empty,
            t.EntitlementKey ?? string.Empty,
            t.Name ?? new Dictionary<string, string>(),
            [.. (t.Fields ?? []).Select(f => new WorkflowField(f.Name ?? string.Empty, f.Type ?? string.Empty, f.Label ?? new Dictionary<string, string>(), f.Choices ?? [], f.Class, f.Entered) { Of = f.Of })],
            t.CompanyField ?? string.Empty,
            t.SubjectFields ?? [],
            t.Title ?? new Dictionary<string, string>(),
            t.Link ?? string.Empty,
            t.BulkApproval,
            t.RequiresApproval,
            t.DecidePermission,
            t.DefaultRoute.ValueKind == JsonValueKind.Undefined ? default : t.DefaultRoute.Clone(),
            t.SubjectEmploymentField,
            t.Confidential,
            t.TellSubjects ?? true,
            t.OwnCancelNotice ?? false,
            t.TitleWhen is { } w ? new WorkflowTitleWhen(w.Field ?? string.Empty, w.Title ?? new Dictionary<string, string>()) : null) { ClosedTitle = t.ClosedTitle, RequesterLink = t.RequesterLink, RequesterLinkIf = t.RequesterLinkIf })];
    }

    /// <summary>The document types of the manifest folders (one <c>workflow.json</c> per module that has any).</summary>
    public static IReadOnlyList<WorkflowDocumentType> FromFolders(IEnumerable<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var types = new List<WorkflowDocumentType>();
        foreach (var folder in folders)
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path))
            {
                types.AddRange(Parse(File.ReadAllText(path)));
            }
        }

        return types;
    }

    private sealed class ManifestFile
    {
        public string? Module { get; init; }

        public List<TypeEntry> DocumentTypes { get; init; } = [];
    }

    private sealed class TypeEntry
    {
        public string? Code { get; init; }

        public string? EntitlementKey { get; init; }

        public Dictionary<string, string>? ClosedTitle { get; init; }

        public Dictionary<string, string>? Name { get; init; }

        public List<FieldEntry>? Fields { get; init; }

        public string? CompanyField { get; init; }

        public List<string>? SubjectFields { get; init; }

        public string? SubjectEmploymentField { get; init; }

        public Dictionary<string, string>? Title { get; init; }

        public string? Link { get; init; }

        public string? RequesterLink { get; init; }

        public string? RequesterLinkIf { get; init; }

        public bool BulkApproval { get; init; }

        public bool RequiresApproval { get; init; }

        public string? DecidePermission { get; init; }

        public JsonElement DefaultRoute { get; init; }

        public bool Confidential { get; init; }

        public bool? TellSubjects { get; init; }

        public bool? OwnCancelNotice { get; init; }

        public TitleWhenEntry? TitleWhen { get; init; }
    }

    private sealed class TitleWhenEntry
    {
        public string? Field { get; init; }

        public Dictionary<string, string>? Title { get; init; }
    }

    private sealed class FieldEntry
    {
        public string? Of { get; init; }

        public string? Name { get; init; }

        public string? Type { get; init; }

        public Dictionary<string, string>? Label { get; init; }

        public List<string>? Choices { get; init; }

        public string? Class { get; init; }

        public bool Entered { get; init; }
    }
}

/// <summary>A module's document types read from its embedded manifest (registered by the host per module).</summary>
public sealed class WorkflowManifestSource(string json) : IWorkflowDocumentTypeSource
{
    public IReadOnlyList<WorkflowDocumentType> Types { get; } = WorkflowManifest.Parse(json);
}

/// <summary>
/// Every registered document type (slice S1.10 build item 1), checked when the host starts: a wrong manifest stops the host
/// instead of failing a request later. A document type's fields are what its route conditions and approver fields may use.
/// </summary>
public sealed partial class WorkflowCatalog
{
    /// <summary>The class of an amount of pay in a request (S1.93, R-2841).</summary>
    public const string SalaryClass = "salary";

    private readonly Dictionary<string, WorkflowDocumentType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<string, RouteField>> _fields = new(StringComparer.Ordinal);

    public WorkflowCatalog(IEnumerable<IWorkflowDocumentTypeSource> sources)
        : this(sources?.SelectMany(s => s.Types) ?? throw new ArgumentNullException(nameof(sources)))
    {
    }

    public WorkflowCatalog(IEnumerable<WorkflowDocumentType> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var problems = new List<string>();
        foreach (var type in types)
        {
            var found = Check(type);
            if (!_types.TryAdd(type.Code, type))
            {
                found.Add("duplicate document type code");
            }

            problems.AddRange(found.Select(p => $"{type.Code}: {p}"));
            _fields[type.Code] = type.Fields.ToDictionary(f => f.Name, f => new RouteField(f.Name, f.Type, f.Choices), StringComparer.Ordinal);
        }

        if (problems.Count > 0)
        {
            throw new InvalidDataException("Workflow manifest problems: " + string.Join("; ", problems));
        }
    }

    public IReadOnlyCollection<WorkflowDocumentType> All => _types.Values;

    public WorkflowDocumentType? Find(string code) => _types.GetValueOrDefault(code);

    /// <summary>Document types without exactly one outcome handler (review S1.10a finding 4); empty when every type has one.</summary>
    public static List<string> HandlerProblems(IEnumerable<string> documentTypes, IEnumerable<string> handlerTypes)
    {
        ArgumentNullException.ThrowIfNull(documentTypes);
        ArgumentNullException.ThrowIfNull(handlerTypes);
        var counts = handlerTypes.GroupBy(t => t, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var code in documentTypes.Order(StringComparer.Ordinal))
        {
            var n = counts.GetValueOrDefault(code);
            if (n != 1)
            {
                problems.Add(n == 0 ? $"{code}: no outcome handler is registered" : $"{code}: {n} outcome handlers are registered (one is allowed)");
            }
        }

        return problems;
    }

    /// <summary>The route fields of a registered document type.</summary>
    public IReadOnlyDictionary<string, RouteField> Fields(string code) => _fields[code];

    [GeneratedRegex("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_.]{0,80}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")]
    private static partial Regex FieldPattern();

    [GeneratedRegex("\\{([a-z0-9_]+)\\}")]
    private static partial Regex Placeholder();

    /// <summary>The problems of one document type (empty when it is valid).</summary>
    public static List<string> Check(WorkflowDocumentType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var problems = new List<string>();
        if (type.Code.Length > 40 || !CodePattern().IsMatch(type.Code) || type.Code[..type.Code.IndexOf('.', StringComparison.Ordinal)] != type.Module)
        {
            problems.Add("code must be <module>.<name> in lower case, at most 40 characters");
        }

        if (string.IsNullOrWhiteSpace(type.EntitlementKey))
        {
            problems.Add("entitlement_key is required");
        }

        Bilingual(type.Name, "name", problems);
        Bilingual(type.Title, "title", problems);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in type.Fields)
        {
            if (!FieldPattern().IsMatch(field.Name) || !names.Add(field.Name))
            {
                problems.Add($"field '{field.Name}' has a bad or duplicate name");
            }

            if (!FieldTypes.All.Contains(field.Type, StringComparer.Ordinal))
            {
                problems.Add($"field '{field.Name}' has unknown type '{field.Type}'");
            }

            if ((field.Type == FieldTypes.Choice) != (field.Choices.Count > 0))
            {
                problems.Add($"field '{field.Name}': choices are required for a choice field and only for it");
            }

            if (field.FieldClass is not (null or "personal" or "restricted" or SalaryClass))
            {
                problems.Add($"field '{field.Name}' has unknown class '{field.FieldClass}' (personal, restricted or salary)");
            }

            if (field.Entered && field.FieldClass != SalaryClass)
            {
                problems.Add($"field '{field.Name}': entered goes with class salary only");
            }

            Bilingual(field.Label, $"field '{field.Name}' label", problems);
        }

        var byName = type.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (!byName.TryGetValue(type.CompanyField, out var company) || company.Type != FieldTypes.Company)
        {
            problems.Add("company_field must name a field of type company");
        }

        foreach (var subject in type.SubjectFields)
        {
            if (!byName.TryGetValue(subject, out var s) || s.Type != FieldTypes.User)
            {
                problems.Add($"subject field '{subject}' must name a field of type user");
            }
        }

        if (type.SubjectEmploymentField is { } employment && (!byName.TryGetValue(employment, out var e) || e.Type != FieldTypes.Text))
        {
            problems.Add($"subject_employment_field '{employment}' must name a field of type text");
        }

        if (type.TitleWhen is { } when)
        {
            Bilingual(when.Title, "title_when title", problems);
            if (!byName.ContainsKey(when.Field))
            {
                problems.Add($"title_when '{when.Field}' names no field");
            }
        }

        if (string.IsNullOrWhiteSpace(type.Link))
        {
            problems.Add("link is required");
        }

        // R-3252: a customer may class the stored field behind a value, and everybody who sees the request reads its title.
        var repeats = type.Fields.Where(f => f.Of is not null).ToList();
        foreach (var field in repeats.Where(f => f.Of!.Split('.').Length != 3 || f.FieldClass is not null))
        {
            problems.Add($"field '{field.Name}': 'of' names a stored field as schema.table.column, and only for a field without a class");
        }

        var inTitle = repeats.Where(f => type.Title.Values.Concat(type.TitleWhen?.Title.Values ?? []).Append(type.Link).Any(t => t.Contains('{' + f.Name + '}', StringComparison.Ordinal))).ToList();
        if (type.ClosedTitle is { } closedTitle)
        {
            Bilingual(closedTitle, "closed_title", problems);
        }

        if (inTitle.Count > 0 && (type.ClosedTitle is null || inTitle.Any(f => type.ClosedTitle.Values.Append(type.Link).Any(t => t.Contains('{' + f.Name + '}', StringComparison.Ordinal)))))
        {
            problems.Add($"the title names {string.Join(", ", inTitle.Select(f => f.Name))}, which a customer may class: closed_title says it without them");
        }

        foreach (var text in type.Title.Values.Concat(type.TitleWhen?.Title.Values ?? []).Concat(type.ClosedTitle?.Values ?? []).Append(type.Link).Append(type.RequesterLink ?? string.Empty))
        {
            foreach (Match m in Placeholder().Matches(text))
            {
                if (m.Groups[1].Value != "document_id" && !byName.ContainsKey(m.Groups[1].Value))
                {
                    problems.Add($"placeholder {{{m.Groups[1].Value}}} names no field");
                }
                else if (byName.GetValueOrDefault(m.Groups[1].Value) is { FieldClass: not null })
                {
                    problems.Add($"placeholder {{{m.Groups[1].Value}}} names a classed field: a title or link is read by everybody who sees the request (S1.84a)");
                }
            }
        }

        var fields = type.Fields.ToDictionary(f => f.Name, f => new RouteField(f.Name, f.Type, f.Choices), StringComparer.Ordinal);
        var (route, routeProblems) = RouteFormat.Parse(type.DefaultRoute, fields, type.BulkApproval);
        problems.AddRange(routeProblems.Select(p => "default_route " + p));
        if (type.Confidential && route is not null)
        {
            problems.AddRange(RouteFormat.ConfidentialProblems(route).Select(p => "default_route " + p));
        }
        return problems;
    }

    /// <summary>The title that goes with a request's values: the ordinary one, or the other one while the field it names has a value (R-3236).</summary>
    public static IReadOnlyDictionary<string, string> TitleOf(WorkflowDocumentType type, IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(values);
        return type.TitleWhen is { } when && values.TryGetValue(when.Field, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? when.Title : type.Title;
    }

    /// <summary>The class of a field for the customer of this request: its own, or the one the customer gave the stored field it repeats (R-3252).</summary>
    public static string? ClassOf(WorkflowField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.FieldClass ?? (field.Of is { } of && of.LastIndexOf('.') is > 0 and var dot
            ? Erp.BuildingBlocks.Application.Security.FieldClassOverlay.Current?.ClassOf(of[..dot], of[(dot + 1)..]) : null);
    }

    /// <summary>A title or link with its placeholders filled from the request's values.</summary>
    public static string Render(string template, Guid documentId, IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        return Placeholder().Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            if (name == "document_id")
            {
                return documentId.ToString();
            }

            return values.TryGetValue(name, out var v) ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()!,
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => v.GetRawText(),
            } : string.Empty;
        });
    }

    private static void Bilingual(IReadOnlyDictionary<string, string> texts, string what, List<string> problems)
    {
        if (!texts.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || !texts.TryGetValue("ur", out var ur) || string.IsNullOrWhiteSpace(ur))
        {
            problems.Add($"{what} needs English and Urdu text");
        }
    }
}
