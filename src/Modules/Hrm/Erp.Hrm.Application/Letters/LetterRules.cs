using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Hrm.Application.Letters;

/// <summary>
/// Pure rules of letters (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08): the standard merge fields, the reading of a letter type from its option list item, the template
/// code of a type, the status moves and the salary rule. No clock, no database.
/// </summary>
public static class LetterRules
{
    public const string English = "en";
    public const string Urdu = "ur";

    public static readonly string[] Languages = [English, Urdu];

    /// <summary>The standard merge fields of letters (the employment, person, assignment, company and source event; FR-HRM-DOC-04). Salary fields come from <see cref="ILetterFieldSource"/>s.</summary>
    public static IReadOnlyList<TemplateFieldDefinition> StandardFields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("letter.number", "text", TemplateFieldClasses.General),
        new("letter.date", "date", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.General),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("employee.father_or_spouse_name", "text", TemplateFieldClasses.Personal),
        new("employee.designation", "text", TemplateFieldClasses.General),
        new("employee.unit", "text", TemplateFieldClasses.General),
        new("employee.employee_type", "text", TemplateFieldClasses.General),
        new("employee.joining_date", "date", TemplateFieldClasses.General),
        new("employee.confirmation_date", "date", TemplateFieldClasses.General),
        new("employee.separation_date", "date", TemplateFieldClasses.General),
        new("event.kind", "text", TemplateFieldClasses.General),
        new("event.effective_date", "date", TemplateFieldClasses.General),
        new("event.notes", "text", TemplateFieldClasses.General),
        new(TextField, "text", TemplateFieldClasses.Personal),
    ];

    /// <summary>The maker's own words (G9, B44, R-3306): personal, since a warning says what somebody did.</summary>
    public const string TextField = "letter.text";

    public const int MostText = 4000;

    /// <summary>The paths the letter service itself fills, not from a source when the draft is made: the number and date at issue, the maker's own words.</summary>
    public static readonly string[] IssueFields = ["letter.number", "letter.date", TextField];

    /// <summary>The template code of a letter type.</summary>
    public static string TemplateCode(string letterType) => LetterEvents.TemplatePrefix + letterType;

    public static bool IsLanguage(string? language) => language is English or Urdu;

    /// <summary>A letter type from its option list item.</summary>
    public static LetterTypeView TypeOf(string code, IReadOnlyDictionary<string, string> label, JsonElement attributes, bool isActive, Guid itemId, long rowVersion, IReadOnlyCollection<TemplateFieldDefinition> catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        bool Flag(string name) => attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        List<string> Strings(string name) => attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Distinct(StringComparer.Ordinal)]
            : [];
        var needsApproval = Flag(LetterTypeAttributes.NeedsApproval);
        var selfService = Flag(LetterTypeAttributes.SelfService) && !needsApproval; // a self-service type needs no approval (Build item 7)
        var declared = Strings(LetterTypeAttributes.Fields);
        var fields = declared.Count > 0 ? declared : [.. catalogue.Where(f => f.FieldClass != TemplateFieldClasses.Salary).Select(f => f.Path)];
        var asked = attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(LetterTypeAttributes.Salary, out var rule) && rule.ValueKind == JsonValueKind.String ? rule.GetString() : null;
        // A type that declares a salary field of its own (the final settlement) always states it, unless it says "optional" itself.
        var own = ContainsSalary(fields, catalogue);
        var salary = own
            ? asked == LetterSalaryRules.Optional ? LetterSalaryRules.Optional : LetterSalaryRules.Required
            : asked is LetterSalaryRules.Optional or LetterSalaryRules.Required ? asked : LetterSalaryRules.None;
        return new LetterTypeView(code, label, needsApproval, selfService, fields, Strings(LetterTypeAttributes.EventKinds), salary != LetterSalaryRules.None, isActive, Flag("system"), itemId, rowVersion,
            salary, Flag(LetterTypeAttributes.NeedsText), own,
            attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(LetterTypeAttributes.HandledBy, out var by) && by.ValueKind == JsonValueKind.String && by.GetString() == LetterHandlers.Hr
                ? LetterHandlers.Hr : LetterHandlers.HrAndPayroll);
    }

    /// <summary>
    /// The paths a letter of the type freezes (R-3301). With the salary: the type's own and the fields of <see cref="SalaryLetterCatalog"/> its text prints (<paramref name="printed"/>), no other (R-3523). Without it:
    /// none of the salary class, whatever the type declares.
    /// </summary>
    public static IReadOnlyList<string> FieldsOf(LetterTypeView type, bool withSalary, IReadOnlyCollection<TemplateFieldDefinition> catalogue, IReadOnlyCollection<string> printed)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(printed);
        var salary = catalogue.Where(f => f.FieldClass == TemplateFieldClasses.Salary).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return withSalary
            ? [.. type.Fields.Where(p => !p.StartsWith(SalaryLetterCatalog.Prefix, StringComparison.Ordinal)).Concat(SalaryPrinted(printed)).Distinct(StringComparer.Ordinal)]
            : [.. type.Fields.Where(p => !salary.Contains(p))];
    }

    /// <summary>Whether the values state a salary: a figure of the salary class or the parts with their amounts, not only what stands beside one (its currency, a date).</summary>
    public static bool StatesSalary(IReadOnlyDictionary<string, object?> flat, IReadOnlyCollection<TemplateFieldDefinition> catalogue)
    {
        ArgumentNullException.ThrowIfNull(flat);
        ArgumentNullException.ThrowIfNull(catalogue);
        return (flat.TryGetValue(SalaryLetterCatalog.Parts, out var parts) && parts is System.Collections.ICollection { Count: > 0 })
            || flat.Any(v => v.Value is not null && !SalaryLetterCatalog.IsBeside(v.Key) && catalogue.Any(f => f.Path == v.Key && f.FieldClass == TemplateFieldClasses.Salary));
    }

    /// <summary>The salary's fields among those a text prints.</summary>
    public static IEnumerable<string> SalaryPrinted(IEnumerable<string> printed) => printed.Where(p => p.StartsWith(SalaryLetterCatalog.Prefix, StringComparison.Ordinal));

    /// <summary>
    /// Whether letters of the type are nothing without the salary in their text (R-3522): those that must state the salary of payroll. One that declares salary fields of its own (the final settlement) may say in its text that all is
    /// settled, without an amount.
    /// </summary>
    public static bool MustPrintSalary(LetterTypeView type, IReadOnlyCollection<TemplateFieldDefinition> catalogue)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.Salary == LetterSalaryRules.Required && !ContainsSalary(type.Fields.Where(p => !p.StartsWith(SalaryLetterCatalog.Prefix, StringComparison.Ordinal)), catalogue);
    }

    /// <summary>Whether a text prints a figure of the salary class: a type that must state the salary is not made with one that does not (R-3522).</summary>
    public static bool PrintsSalary(IReadOnlyCollection<string> printed, IReadOnlyCollection<TemplateFieldDefinition> catalogue)
    {
        ArgumentNullException.ThrowIfNull(printed);
        ArgumentNullException.ThrowIfNull(catalogue);
        return printed.Any(p => !SalaryLetterCatalog.IsBeside(p.Split("[]")[0]) && catalogue.Any(f => f.Path == p && f.FieldClass == TemplateFieldClasses.Salary))
            || printed.Contains($"{SalaryLetterCatalog.Parts}[].{SalaryLetterCatalog.PartAmount}");
    }

    /// <summary>Whether letters of the type tell of a raise before it begins (R-3523): the increment letter, and a type an administrator made for salary revisions.</summary>
    public static bool TellsComingRaise(string code, IReadOnlyCollection<string>? eventKinds) => code == IncrementType || eventKinds?.Contains(SalaryRevision) == true;

    /// <summary>
    /// The kept values of a letter as they are read (R-3523): the salary fields its text prints (all when <paramref name="printed"/> is null: the text is not known here), and no raise that begins after the letter's
    /// day in a letter that does not tell of one.
    /// </summary>
    public static void Show(JsonObject data, IReadOnlyCollection<string>? printed, bool comingRaise, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data["salary"] is not JsonObject salary)
        {
            return;
        }

        var coming = !comingRaise && salary["raise_from"] is JsonValue v && v.TryGetValue<string>(out var text)
            && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) && from > day;
        var kept = printed is null ? null : SalaryPrinted(printed).Select(p => p[SalaryLetterCatalog.Prefix.Length..].Split("[]")[0]).ToHashSet(StringComparer.Ordinal);
        foreach (var name in salary.Select(p => p.Key).ToList())
        {
            if (kept?.Contains(name) == false || (coming && SalaryLetterCatalog.IsRaise(SalaryLetterCatalog.Prefix + name)))
            {
                salary.Remove(name);
            }
        }
    }

    private const string IncrementType = "increment";
    private const string SalaryRevision = "salary_revision";

    /// <summary>The maker's own words as they are kept: line breaks stay, every other control character goes, nothing for nothing.</summary>
    public static string? CleanText(string? text)
    {
        var clean = new string([.. (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Where(c => c is '\n' or '\t' || !char.IsControl(c))]).Trim();
        return clean.Length == 0 ? null : clean;
    }

    /// <summary>True when any declared merge field is of the salary class (FR-HRM-DOC-08): the type is a salary letter.</summary>
    public static bool ContainsSalary(IEnumerable<string> fields, IReadOnlyCollection<TemplateFieldDefinition> catalogue)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(catalogue);
        return fields.Any(path => catalogue.Any(f => f.Path == path && f.FieldClass == TemplateFieldClasses.Salary));
    }

    /// <summary>The attributes document a type is stored with (the inverse of <see cref="TypeOf"/>).</summary>
    public static Dictionary<string, object?> AttributesOf(bool needsApproval, bool selfService, IReadOnlyList<string>? fields, IReadOnlyList<string>? eventKinds, string salary = LetterSalaryRules.None, bool needsText = false, string handledBy = LetterHandlers.HrAndPayroll)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [LetterTypeAttributes.NeedsApproval] = needsApproval,
            [LetterTypeAttributes.SelfService] = selfService && !needsApproval,
            [LetterTypeAttributes.Salary] = salary, // always said, so that a release never takes it for missing (R-3308)
            [LetterTypeAttributes.HandledBy] = handledBy, // the same
        };
        if (needsText)
        {
            attributes[LetterTypeAttributes.NeedsText] = true;
        }

        if (fields is { Count: > 0 })
        {
            attributes[LetterTypeAttributes.Fields] = fields.Distinct(StringComparer.Ordinal).ToArray();
        }

        if (eventKinds is { Count: > 0 })
        {
            attributes[LetterTypeAttributes.EventKinds] = eventKinds.Distinct(StringComparer.Ordinal).ToArray();
        }

        return attributes;
    }

    /// <summary>Checks a type write: the merge fields must be in the catalogue; a self-service type cannot need approval; a code is lower-case letters, digits and underscores.</summary>
    public static Dictionary<string, string[]> CheckType(LetterTypeWrite write, IReadOnlyCollection<TemplateFieldDefinition> catalogue, bool adding)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(catalogue);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (adding && (string.IsNullOrWhiteSpace(write.Code) || write.Code.Length > 40 || !write.Code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')))
        {
            errors["code"] = [LetterErrors.TypeRequired];
        }

        if (write.Fields is { } fields && fields.Any(path => catalogue.All(f => f.Path != path)))
        {
            errors["fields"] = [LetterErrors.TypeUnknown];
        }

        if (write is { NeedsApproval: true, SelfService: true })
        {
            errors["selfService"] = [LetterErrors.NeedsApproval];
        }

        if (write.Salary is { } salary && !LetterSalaryRules.All.Contains(salary))
        {
            errors["salary"] = [LetterErrors.TypeUnknown];
        }

        if (write.HandledBy is { } handledBy && !LetterHandlers.All.Contains(handledBy))
        {
            errors["handledBy"] = [LetterErrors.TypeUnknown];
        }

        return errors;
    }

    /// <summary>The statuses from which a letter may be cancelled.</summary>
    public static bool CanCancel(string status) => status is LetterStatuses.Draft or LetterStatuses.Approved or LetterStatuses.Issued or LetterStatuses.Acknowledged;

    /// <summary>True for a status after which the letter has its gap-free number (a cancelled letter may or may not have one).</summary>
    public static bool HasNumber(string status, string letterNo) => status is LetterStatuses.Issued or LetterStatuses.Acknowledged || !IsPlaceholder(letterNo);

    /// <summary>A draft's number until issue: <c>DRAFT-</c> and the letter's id. No numbering scheme can produce it (the service refuses a scheme that starts so).</summary>
    public static string Placeholder(Guid id) => "DRAFT-" + id.ToString("N");

    public static bool IsPlaceholder(string letterNo) => letterNo.StartsWith("DRAFT-", StringComparison.Ordinal);

    /// <summary>Nests flat dotted paths (<c>employee.full_name</c>) into the document the template reads.</summary>
    public static Dictionary<string, object?> Nest(IEnumerable<KeyValuePair<string, object?>> flat)
    {
        ArgumentNullException.ThrowIfNull(flat);
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (path, value) in flat)
        {
            var segments = path.Split('.');
            var node = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (!node.TryGetValue(segments[i], out var child) || child is not Dictionary<string, object?> next)
                {
                    next = new Dictionary<string, object?>(StringComparer.Ordinal);
                    node[segments[i]] = next;
                }

                node = next;
            }

            node[segments[^1]] = value;
        }

        return root;
    }
}
