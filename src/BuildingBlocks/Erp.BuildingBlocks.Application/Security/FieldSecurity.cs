using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Entities;

namespace Erp.BuildingBlocks.Application.Security;

/// <summary>What a role may do with one field (FR-KRN-IAM-13). Ordered from closed to open: the most open wins (Q4).</summary>
public enum FieldAccessLevel
{
    Hidden = 0,
    Masked = 1,
    ReadOnly = 2,
    Editable = 3,
}

/// <summary>
/// One field of a resource: its key in field rules (the column name, for example <c>gross_amount</c>), its JSON name in
/// API answers and its field class (data-design key <c>field_class</c>: salary, personal, restricted).
/// <see cref="IsCustom"/> marks the custom-field container; its keys are ruled as <c>custom.&lt;key&gt;</c> (FR-KRN-MET-02).
/// <see cref="IsName"/> marks a column that names the person (data-design key <c>names</c>, R-533, R-600): personal, and the access
/// log records a list that shows no other classed field once per user, table and day.
/// </summary>
/// <remarks><paramref name="DesignClass"/>: the class the data design gave the field, set only when an administrator raised it (FR-ADM-SEC-05); field rules then take the
/// stricter of the two classes' levels, so raising a class never opens a field (review S1.74a1 M1).</remarks>
public sealed record FieldInfo(string Key, string PropertyName, string? FieldClass, bool IsCustom = false, bool IsName = false, string? DesignClass = null)
{
    public string JsonName { get; } = JsonNamingPolicy.CamelCase.ConvertName(PropertyName);
}

/// <summary>
/// The fields of one resource as the API shows them (generated from the data design). Inside a request or job whose customer gave fields a class of their own
/// (<see cref="FieldClassOverlay.Current"/>, FR-ADM-SEC-05), <see cref="Fields"/> carries those classes, so field rules by class, the access log and export approval
/// follow them everywhere the catalogue is read.
/// </summary>
public sealed class FieldCatalog(string resource, IReadOnlyList<FieldInfo> fields)
{
    public string Resource { get; } = resource;

    /// <summary>The fields as the data design made them, without a customer's classes.</summary>
    public IReadOnlyList<FieldInfo> DesignFields { get; } = fields;

    public IReadOnlyList<FieldInfo> Fields => FieldClassOverlay.Current is { } overlay ? overlay.Apply(this) : DesignFields;

    public FieldInfo? Find(string key) => Fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));
}

/// <summary>
/// The access of the current user to each field of a resource, already merged over their roles. A custom field without
/// its own rule follows the <c>custom</c> field; a key the catalogue does not know is hidden.
/// </summary>
public sealed class FieldAccessMap
{
    public const string CustomPrefix = "custom.";

    private readonly Dictionary<string, FieldAccessLevel> _levels;

    public FieldAccessMap(IReadOnlyDictionary<string, FieldAccessLevel> levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        _levels = new Dictionary<string, FieldAccessLevel>(levels, StringComparer.Ordinal);
    }

    /// <summary>Every field editable (the tenant-isolation suite's allow-all double, and resources without rules).</summary>
    public static FieldAccessMap Unrestricted(FieldCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return new FieldAccessMap(catalog.Fields.ToDictionary(f => f.Key, _ => FieldAccessLevel.Editable, StringComparer.Ordinal));
    }

    public IReadOnlyDictionary<string, FieldAccessLevel> Levels => _levels;

    public FieldAccessLevel Of(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_levels.TryGetValue(key, out var level))
        {
            return level;
        }

        return key.StartsWith(CustomPrefix, StringComparison.Ordinal) && _levels.TryGetValue("custom", out var custom) ? custom : FieldAccessLevel.Hidden;
    }

    public bool CanEdit(string key) => Of(key) == FieldAccessLevel.Editable;

    /// <summary>Whether the value itself may be shown: see <see cref="FieldAccessLevels.Shows"/>.</summary>
    public bool Shows(string key) => Of(key).Shows();

    /// <summary>The most open access of several maps, field by field (ruling Q4); no map: every field hidden.</summary>
    public static FieldAccessMap Merge(IReadOnlyCollection<FieldAccessMap> maps)
    {
        ArgumentNullException.ThrowIfNull(maps);
        var keys = maps.SelectMany(m => m._levels.Keys).Distinct(StringComparer.Ordinal);
        return new FieldAccessMap(keys.ToDictionary(k => k, k => maps.Max(m => m.Of(k)), StringComparer.Ordinal));
    }

    /// <summary>True when both maps give every field the same access.</summary>
    public bool SameAs(FieldAccessMap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _levels.Keys.Union(other._levels.Keys, StringComparer.Ordinal).All(k => Of(k) == other.Of(k));
    }
}

/// <summary>Reading a level (S1.93, R-2840).</summary>
public static class FieldAccessLevels
{
    /// <summary>
    /// Whether the value itself may be shown. A masked value may not: a reader that shows a whole amount or nothing asks this, never "not hidden", which showed a masked amount in full. A reader that knows how
    /// to mask handles each level itself and stands on the reviewed list of the test <c>FieldLevelTests</c>.
    /// </summary>
    public static bool Shows(this FieldAccessLevel level) => level >= FieldAccessLevel.ReadOnly;
}

/// <summary>
/// One role assignment's part in a field-access decision: the rows its data scope covers (null: every row) and the
/// fields as that role alone sees them.
/// </summary>
/// <param name="Covers">The rows the assignment's data scope covers; null: every row.</param>
/// <param name="Map">The fields as that role alone sees them.</param>
/// <param name="ThroughParent">Whether the rows are placed by a parent row, so that judging one in memory asks the database (S1.84b).</param>
public sealed record FieldAccessPart<T>(Expression<Func<T, bool>>? Covers, FieldAccessMap Map, bool ThroughParent = false)
    where T : class
{
    private Func<T, bool>? _covers;

    /// <summary>Whether the part covers this row, judged in memory; the rule is compiled once for the plan (review S1.84 L3).</summary>
    public bool CoversRow(T row) => Covers is null || (_covers ??= Covers.Compile())(row);
}

/// <summary>
/// Field access per row (review S1.06 finding 3, CR-025): a row's fields are the most open access among the roles that
/// grant the action <b>and whose data scope covers that row</b>, so a rule written for one's own records (the Employee
/// role's salary rule) never opens the fields of rows seen through another role. <see cref="Uniform"/> is set when the
/// answer is the same for every row, which needs no query.
/// </summary>
/// <remarks>
/// <see cref="CoversEveryRow"/> (S1.84a, R-2285): whether the roles together cover every row. False: a row outside every part exists, and a reader that must close it asks
/// <see cref="FieldAccessPlans.OfCovered{T}"/> or passes <c>coveredOnly</c>; the uniform answer alone does not say it.
/// </remarks>
public sealed class FieldAccessPlan<T>(FieldAccessMap? uniform, IReadOnlyList<FieldAccessPart<T>> parts, bool? coversEveryRow = null, FieldAccessMap? uncovered = null)
    where T : class
{
    /// <summary>
    /// The access to a row no part covers, in a plan for reading: every field with a class hidden (S1.84b, R-2297). Null: all the parts answer for it together, because the scope check
    /// answers for a change. Until then they did for reading too, on the assumption that the reader had asked the data scope of this very table: a page that asks the employment instead
    /// showed a salary through a payroll right for another company.
    /// </summary>
    public FieldAccessMap? Uncovered { get; } = uncovered;

    public FieldAccessMap? Uniform { get; } = uniform;

    public IReadOnlyList<FieldAccessPart<T>> Parts { get; } = parts;

    public bool CoversEveryRow { get; } = coversEveryRow ?? parts.Any(p => p.Covers is null);
}

/// <summary>Resolves a <see cref="FieldAccessPlan{T}"/> for stored rows.</summary>
public static class FieldAccessPlans
{
    /// <summary>A plan with the same answer for every row.</summary>
    public static FieldAccessPlan<T> Same<T>(FieldAccessMap map)
        where T : class => new(map, [], coversEveryRow: true);

    /// <summary>
    /// The access to the fields of one row through the roles whose data scope covers that row, every field hidden when none does (S1.84a, R-2280, R-2285): for a reader that shows
    /// something on the strength of a field rule alone, so an uncovered row must stay closed. The row may be one that is not stored (a probe with the locating columns). Only for a
    /// table located by its own columns: the scope is judged in memory, as the scope check of one row does.
    /// </summary>
    public static FieldAccessMap OfCovered<T>(this FieldAccessPlan<T> plan, T row)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(row);
        return plan is { Uniform: { } uniform, CoversEveryRow: true }
            ? uniform
            : FieldAccessMap.Merge([.. plan.Parts.Where(p => p.CoversRow(row)).Select(p => p.Map)]);
    }

    /// <summary>
    /// The field access of each stored row: one id query per part whose scope is not "every row". A row no part covers
    /// shows no field with a class when the plan is for reading (<see cref="FieldAccessPlan{T}.Uncovered"/>); else all parts judge it together, because the scope check answers for a change. A row that
    /// is not stored (a new one before it is saved, a probe with the locating columns) is judged in memory by those columns, as the scope check does.
    /// </summary>
    public static async Task<IReadOnlyList<FieldAccessMap>> ResolveAsync<T>(this FieldAccessPlan<T> plan, IReadOnlyList<T> rows, IScopeQuerySource source, CancellationToken cancellationToken)
        where T : class, IEntity
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(source);
        if (plan.Uniform is { } uniform && (plan.CoversEveryRow || plan.Uncovered is null))
        {
            return rows.Select(_ => uniform).ToList();
        }

        var ids = rows.Select(r => r.Id).Distinct().ToArray();
        var covered = new List<HashSet<Guid>?>(plan.Parts.Count);
        foreach (var part in plan.Parts)
        {
            covered.Add(part.Covers is null || ids.Length == 0
                ? null
                : (await source.IdsAsync(source.Rows<T>().Where(part.Covers).Where(e => ids.Contains(e.Id)), cancellationToken).ConfigureAwait(false)).ToHashSet());
        }

        var all = plan.Uncovered ?? FieldAccessMap.Merge(plan.Parts.Select(p => p.Map).ToList());
        var cache = new Dictionary<string, FieldAccessMap>(StringComparer.Ordinal);
        var result = new List<FieldAccessMap>(rows.Count);
        foreach (var row in rows)
        {
            var hits = Enumerable.Range(0, plan.Parts.Count).Where(i => covered[i] is null || covered[i]!.Contains(row.Id) || (NotStored(row, plan.Parts[i]) && plan.Parts[i].CoversRow(row))).ToList();
            if (hits.Count == 0)
            {
                result.Add(all);
                continue;
            }

            var key = string.Join(',', hits);
            if (!cache.TryGetValue(key, out var map))
            {
                map = FieldAccessMap.Merge(hits.Select(i => plan.Parts[i].Map).ToList());
                cache[key] = map;
            }

            result.Add(map);
        }

        return result;
    }

    /// <summary>A row the id query did not find may be new: its own columns place it. One placed by a parent is judged so only when it has no id (then it is a probe), never row by row over a list.</summary>
    private static bool NotStored<T>(T row, FieldAccessPart<T> part)
        where T : class, IEntity => !part.ThroughParent || row.Id == Guid.Empty;

    /// <summary>
    /// Whether the caller sees a field for one row, stored or a probe with the locating columns: through a role that reads <paramref name="catalog"/>'s resource and whose data scope covers
    /// the row (S1.84b, R-2297). The row may be of another table than the field, when that table places it: the amount of a fund entry is judged by the person's account.
    /// </summary>
    public static async Task<FieldAccessLevel> LevelAsync<T>(this IFieldAccess fields, FieldCatalog catalog, ScopeTarget<T> target, T row, string field, IScopeQuerySource source, CancellationToken cancellationToken)
        where T : class, IEntity
    {
        ArgumentNullException.ThrowIfNull(fields);
        var plan = await fields.PlanAsync(catalog, target, "read", source, cancellationToken).ConfigureAwait(false);
        return (await plan.ResolveAsync([row], source, cancellationToken).ConfigureAwait(false))[0].Of(field);
    }

    /// <summary>
    /// The stored rows whose field access gives <paramref name="field"/> at least <paramref name="level"/>, as a predicate the database can apply (S1.52b, CR-130 b:
    /// a report adds up and pages the rows a caller may read in SQL instead of resolving every row in memory). It answers exactly as <see cref="ResolveAsync"/> does
    /// row by row: a row gets the most open level of the parts that cover it (<see cref="FieldAccessMap.Merge"/>), and a row no part covers gets <see cref="FieldAccessPlan{T}.Uncovered"/> in a plan for reading, else the
    /// most open level of all parts.
    /// </summary>
    /// <remarks>
    /// <paramref name="coveredOnly"/> (S1.84a, R-2285): a row no part covers never reaches the level. For a list whose rows are located by another resource's scope than the one
    /// whose field rules are asked (a report over employments that shows a person's date of birth): there the scope check does not answer for the uncovered row.
    /// </remarks>
    public static Expression<Func<T, bool>> RowsWhere<T>(this FieldAccessPlan<T> plan, string field, FieldAccessLevel level, bool coveredOnly = false)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(plan);
        coveredOnly |= plan.Uncovered is { } uncovered && uncovered.Of(field) < level;
        var row = Expression.Parameter(typeof(T), "row");
        if (plan.Uniform is { } uniform && (!coveredOnly || plan.CoversEveryRow))
        {
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(uniform.Of(field) >= level), row);
        }

        var opening = plan.Parts.Where(p => p.Map.Of(field) >= level).ToList();
        if (opening.Count == 0)
        {
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), row);
        }

        if (opening.Any(p => p.Covers is null))
        {
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(true), row); // a part that covers every row opens it
        }

        Expression Covers(FieldAccessPart<T> part) =>
            part.Covers is null ? Expression.Constant(true) : new Rebind(part.Covers.Parameters[0], row).Visit(part.Covers.Body)!;
        var reached = opening.Select(Covers).Aggregate(Expression.OrElse);
        if (coveredOnly || plan.Parts.Any(p => p.Covers is null))
        {
            return Expression.Lambda<Func<T, bool>>(reached, row); // every row that counts is covered by some part: only the covering parts count
        }

        // A row none of the parts covers gets the merge of all, which an opening part reaches.
        var coveredByAny = plan.Parts.Select(Covers).Aggregate(Expression.OrElse);
        return Expression.Lambda<Func<T, bool>>(Expression.OrElse(reached, Expression.Not(coveredByAny)), row);
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}

/// <summary>
/// Field access of the current user (FR-KRN-IAM-13, FR-KRN-MET-02, GHR-06): the merged access of their roles that grant
/// <c>resource.action</c> and are valid for the row's company (all companies when the row has none).
/// </summary>
public interface IFieldAccess
{
    /// <summary>
    /// The merged access of the roles granting the action that are valid for the company (all companies when null).
    /// Used for new rows (create) and for "what may the caller open" checks; stored rows use <see cref="PlanAsync"/>.
    /// </summary>
    ValueTask<FieldAccessMap> ForAsync(FieldCatalog catalog, string action, Guid? companyId, CancellationToken cancellationToken);

    /// <summary>
    /// Field access for a search over many records of the company (audit change search and export, review S1.07 finding
    /// 1): only roles granting the action whose data scope covers every record of <paramref name="catalog"/>'s resource in
    /// that company count (scope "all" or the company itself, without conditions; every role when the resource is not
    /// <paramref name="isScoped"/>). A role that opens a field on some records only (the Employee's own salary) opens it
    /// in the record's history, never in a search across records.
    /// </summary>
    ValueTask<FieldAccessMap> ForEveryRowAsync(FieldCatalog catalog, bool isScoped, string action, Guid? companyId, CancellationToken cancellationToken);

    /// <summary>
    /// Field access to <paramref name="catalog"/> through the roles that hold <paramref name="permission"/> for every record (all companies, a data scope of
    /// <paramref name="scopeResource"/> without conditions); null when no role does. For a copy of whole tables (S1.74b2), where the right to read
    /// a table may be another resource's permission while the field rules stay the table's own.
    /// </summary>
    ValueTask<FieldAccessMap?> ForEveryRowGrantedAsync(FieldCatalog catalog, bool isScoped, string permission, string scopeResource, CancellationToken cancellationToken);

    /// <summary>Field access per stored row: only roles whose data scope covers the row count (review S1.06 finding 3).</summary>
    ValueTask<FieldAccessPlan<T>> PlanAsync<T>(FieldCatalog catalog, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class;
}

/// <summary>
/// Applies field access to API answers and requests: hidden fields are left out, masked fields show only their last four
/// characters (ruling Q5), and a change to a field that is not editable is reported, never silently dropped.
/// </summary>
public static partial class FieldShaping
{
    public const string NotEditable = "errors.access.field_not_editable";

    private const string MaskPrefix = "****";

    public static JsonObject Shape(JsonObject answer, FieldCatalog catalog, FieldAccessMap access)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(access);
        foreach (var field in catalog.Fields)
        {
            var level = access.Of(field.Key);
            if (level == FieldAccessLevel.Hidden)
            {
                answer.Remove(field.JsonName);
                continue;
            }

            if (field.IsCustom)
            {
                if (answer[field.JsonName] is JsonObject custom)
                {
                    ShapeCustom(custom, access);
                }

                continue;
            }

            if (level == FieldAccessLevel.Masked && answer.ContainsKey(field.JsonName))
            {
                answer[field.JsonName] = Mask(answer[field.JsonName]);
            }
        }

        return answer;
    }

    /// <summary>
    /// Applies the rules of each custom field (<c>custom.&lt;key&gt;</c>, FR-KRN-MET-02) to a custom-field object in place:
    /// hidden keys are removed and masked keys masked. Also used for custom values before and after in the audit history.
    /// </summary>
    public static void ShapeCustom(JsonObject custom, FieldAccessMap access)
    {
        ArgumentNullException.ThrowIfNull(custom);
        ArgumentNullException.ThrowIfNull(access);
        foreach (var key in custom.Select(p => p.Key).ToList())
        {
            var keyLevel = access.Of(FieldAccessMap.CustomPrefix + key);
            if (keyLevel == FieldAccessLevel.Hidden)
            {
                custom.Remove(key);
            }
            else if (keyLevel == FieldAccessLevel.Masked)
            {
                custom[key] = Mask(custom[key]);
            }
        }
    }

    /// <summary>
    /// The keys of salary, personal and restricted fields an answer shows unmasked (read-only or editable access and a value
    /// present in at least one shaped row), sorted; the access log records them (slice S1.07 Q6). Masked and hidden fields
    /// are not counted.
    /// </summary>
    public static IReadOnlyList<string> SensitiveShown(IReadOnlyList<JsonObject> shaped, FieldCatalog catalog, IReadOnlyList<FieldAccessMap> access)
    {
        ArgumentNullException.ThrowIfNull(shaped);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(access);
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var field in catalog.Fields.Where(f => f.FieldClass is not null && !f.IsCustom))
        {
            for (var i = 0; i < shaped.Count; i++)
            {
                if (access[i].Of(field.Key) >= FieldAccessLevel.ReadOnly && shaped[i][field.JsonName] is not null)
                {
                    shown.Add(field.Key);
                    break;
                }
            }
        }

        return [.. shown];
    }

    /// <summary>
    /// "****", followed by the last four characters only of a long number or code, which finds an account, an identifier or a telephone again (<see cref="FindsAgain"/>). Everything else shows nothing of itself, because its
    /// end is a part of what it says: a date, a choice, a name, a sentence, a short value, a number, yes or no, a list or an object (S1.93, R-2851; X3, R-3347). Null stays null.
    /// </summary>
    public static JsonNode? Mask(JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.TryGetValue<string>(out var str) ? str : v.ToJsonString().Trim('"') : string.Empty;
        return JsonValue.Create(FindsAgain(text) ? MaskPrefix + text[^4..] : MaskPrefix);
    }

    /// <summary>The shortest text and the fewest digits of a number whose end may be shown.</summary>
    private const int LongNumber = 8;
    private const int NumberDigits = 5;

    /// <summary>
    /// Whether a text is a long number or code: digits, capital letters and hyphens, or a telephone number with its signs and spaces; never words, a date however it is written (<see cref="IsDate"/>) or an amount with decimals.
    /// </summary>
    private static bool FindsAgain(string text)
    {
        if (text.Length < LongNumber || text.Count(char.IsAsciiDigit) < NumberDigits)
        {
            return false;
        }

        var letters = text.Any(char.IsAsciiLetterUpper);
        return text.All(c => char.IsAsciiDigit(c) || c == '-' || (letters ? char.IsAsciiLetterUpper(c) : c is '+' or ' ' or '(' or ')')) && !IsDate(text);
    }

    private static readonly string[] Months = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] EightDigits = ["yyyyMMdd", "ddMMyyyy", "MMddyyyy"];

    /// <summary>
    /// A date, a range of years or several dates, with any separator or none: every part is a year, a number of one or two digits or a month, or the whole is the eight digits of a day. A number that only looks like one shows less
    /// than it could, never more.
    /// </summary>
    private static bool IsDate(string text)
    {
        var parts = DateParts().Matches(text).Select(m => m.Value).ToList();
        static bool Year(string p) => p.Length == 4 && (p.StartsWith("19", StringComparison.Ordinal) || p.StartsWith("20", StringComparison.Ordinal));
        if (parts is [{ Length: 8 } day])
        {
            return EightDigits.Any(f => DateOnly.TryParseExact(day, f, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) && d.Year is >= 1900 and < 2100);
        }

        return parts.Count > 1 && parts.All(p => char.IsAsciiDigit(p[0]) ? p.Length <= 2 || Year(p) : Months.Any(m => p.StartsWith(m, StringComparison.Ordinal)));
    }

    [System.Text.RegularExpressions.GeneratedRegex("[0-9]+|[A-Z]+")]
    private static partial System.Text.RegularExpressions.Regex DateParts();

    /// <summary>
    /// True when a request leaves a field the caller may not edit as it is: no value sent, or (on update) the same value
    /// as stored.
    /// </summary>
    public static bool Unchanged(object? requested, object? current, bool update) =>
        requested is null || (update && Same(requested, current));

    public static bool Same(object? requested, object? current) => (requested, current) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (JsonElement r, JsonDocument c) => JsonElement.DeepEquals(r, c.RootElement),
        (JsonElement r, JsonElement c) => JsonElement.DeepEquals(r, c),
        (string r, System.Net.IPAddress c) => System.Net.IPAddress.TryParse(r, out var ip) && ip.Equals(c),
        (string r, string c) => string.Equals(r, c, StringComparison.Ordinal),
        (System.Collections.IEnumerable r, System.Collections.IEnumerable c) => r.Cast<object?>().SequenceEqual(c.Cast<object?>()),
        _ => requested.Equals(current),
    };

    /// <summary>
    /// The custom-field object after a write (FR-KRN-MET-02). Editable keys take the requested value (a missing one is
    /// removed); other keys keep their stored value, and a different requested value for them is added to
    /// <paramref name="denied"/> as <c>custom.&lt;key&gt;</c>.
    /// </summary>
    public static JsonDocument MergeCustom(JsonElement? requested, JsonDocument? current, FieldAccessMap access, ICollection<string> denied)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(denied);
        var stored = current?.RootElement.ValueKind == JsonValueKind.Object ? JsonNode.Parse(current.RootElement.GetRawText())!.AsObject() : [];
        if (requested is not { ValueKind: JsonValueKind.Object } incoming)
        {
            return JsonDocument.Parse(stored.ToJsonString());
        }

        var result = new JsonObject();
        foreach (var (key, value) in stored)
        {
            if (!access.CanEdit(FieldAccessMap.CustomPrefix + key))
            {
                result[key] = value?.DeepClone();
            }
        }

        foreach (var property in incoming.EnumerateObject())
        {
            var key = FieldAccessMap.CustomPrefix + property.Name;
            var value = JsonNode.Parse(property.Value.GetRawText());
            if (access.CanEdit(key))
            {
                result[property.Name] = value;
            }
            else if (!(stored.TryGetPropertyValue(property.Name, out var old) && JsonNode.DeepEquals(value, old)))
            {
                denied.Add(key);
            }
        }

        return JsonDocument.Parse(result.ToJsonString());
    }
}

/// <summary>Records of a resource one user would see: the count and the ids of the first page (FR-ADM-ROL-06).</summary>
public sealed record ScopePreviewResult(long Count, IReadOnlyList<Guid> FirstPage);

/// <summary>
/// One resource of a module as access control sees it (generated per table): its fields and a way to count and list the
/// rows a given data-scope filter lets through. Lets the kernel preview any module's resource without referencing it.
/// </summary>
/// <remarks>
/// <see cref="ReadAccess"/> (slice S1.07): the caller's field access to one record for <c>read</c>, or null when the record
/// does not exist or is outside the caller's data scope (soft-deleted records count, so their history stays visible). The
/// record-history endpoint shows before and after values through it.
/// <see cref="PayWithoutClass"/>: the design says that the table holds pay though no field has the class salary (R-2683).
/// </remarks>
public sealed record ResourceAccess(
    string Resource,
    FieldCatalog Fields,
    bool IsScoped,
    Func<IServiceProvider, IDataScopeFilter, int, CancellationToken, Task<ScopePreviewResult>> Preview,
    Func<IServiceProvider, Guid, CancellationToken, Task<FieldAccessMap?>>? ReadAccess = null,
    bool PayWithoutClass = false)
{
    /// <summary>
    /// True when what the resource answers is about pay, so a phone passes the check of payslips first. The classes the customer gave count (<see cref="FieldClassOverlay.Current"/>), one of its own fields
    /// included, so ask it for the request in progress and never keep the answer.
    /// </summary>
    public bool HoldsPay => PayWithoutClass || Fields.Fields.Any(f => f.FieldClass == "salary") || FieldClassOverlay.Current?.GivesPayToOwnField(Resource) == true;
}

/// <summary>Every resource of the modules the host loads (registered by the host from each module's generated catalogue).</summary>
/// <param name="resources">The resources with their generated fields.</param>
/// <param name="handWritten">Fields a service made by hand and asks field rules about (the files of a record that has no file column, a sealed position): they join the fields of their resource,
/// so a rule may name them, the role console shows them, and "a rule opens a field only as far as one's own access" covers them (S1.84a, review M2).</param>
public sealed class ResourceCatalog(IEnumerable<ResourceAccess> resources, IEnumerable<FieldCatalog>? handWritten = null)
{
    private readonly Dictionary<string, ResourceAccess> _byName = Join(resources, handWritten ?? []).ToDictionary(r => r.Resource, StringComparer.Ordinal);

    private static IEnumerable<ResourceAccess> Join(IEnumerable<ResourceAccess> resources, IEnumerable<FieldCatalog> handWritten)
    {
        var extra = handWritten.ToLookup(c => c.Resource, StringComparer.Ordinal);
        var known = resources.ToList();
        var unknown = extra.Select(e => e.Key).Except(known.Select(r => r.Resource), StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException("Fields made by hand for a resource the catalogue does not know would be dropped unseen: " + string.Join(", ", unknown));
        }

        return known.Select(r => extra[r.Resource].SelectMany(c => c.DesignFields).Where(f => !r.Fields.DesignFields.Any(d => d.Key == f.Key)).DistinctBy(f => f.Key).ToList() is { Count: > 0 } added
            ? r with { Fields = new FieldCatalog(r.Resource, [.. r.Fields.DesignFields, .. added]) }
            : r);
    }

    public IReadOnlyCollection<ResourceAccess> All => _byName.Values;

    public ResourceAccess? Find(string resource) => _byName.GetValueOrDefault(resource);

    /// <summary>Every field some reader asks field rules about, generated and hand-written; none for a resource the host does not know.</summary>
    public IEnumerable<FieldInfo> FieldsOf(string resource) => Find(resource)?.Fields.Fields ?? [];
}

/// <summary>
/// The classes a customer's administrators gave to fields (FR-ADM-SEC-05; slice S1.74a, R-1266), keyed by resource and field key (a custom field as
/// <c>custom.&lt;code&gt;</c>). It only adds a class to a field that has none or raises personal to restricted (<see cref="MayGive"/>): the service refuses
/// anything else, and <see cref="Apply"/> ignores it too. Set for the current request or job (<see cref="Current"/>) by the host from the customer's cached settings snapshot.
/// </summary>
public sealed class FieldClassOverlay
{
    private static readonly AsyncLocal<FieldClassOverlay?> CurrentValue = new();
    private readonly IReadOnlyDictionary<(string Resource, string Key), string> _classes;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FieldCatalog, IReadOnlyList<FieldInfo>> _applied = new(ReferenceEqualityComparer.Instance);

    public FieldClassOverlay(IReadOnlyDictionary<(string Resource, string Key), string> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        _classes = classes;
    }

    /// <summary>The overlay of the request or job in progress (null: the design's classes only).</summary>
    public static FieldClassOverlay? Current
    {
        get => CurrentValue.Value;
        set => CurrentValue.Value = value;
    }

    public bool IsEmpty => _classes.Count == 0;

    /// <summary>
    /// Whether an administrator may give <paramref name="given"/> to a field whose design class is <paramref name="designClass"/> (R-1266): any class to a field
    /// without one, and restricted to a personal field (restricted is hidden wherever personal is masked). A salary or restricted class from the design never
    /// changes, and personal never becomes salary: the salary class opens the field to the payroll roles, which would loosen it for them.
    /// </summary>
    public static bool MayGive(string? designClass, string given) => designClass switch
    {
        null => given is "personal" or "restricted" or "salary",
        "personal" => given == "restricted",
        _ => false,
    };

    /// <summary>The administrator's class of a field, or null.</summary>
    public string? ClassOf(string resource, string key) => _classes.TryGetValue((resource, key), out var c) ? c : null;

    /// <summary>The custom-field keys of a resource the administrators classed.</summary>
    public IEnumerable<string> CustomKeys(string resource) =>
        _classes.Keys.Where(k => k.Resource == resource && k.Key.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal)).Select(k => k.Key);

    /// <summary>Whether a field the customer made itself on this resource has the class salary.</summary>
    public bool GivesPayToOwnField(string resource) => _classes.Count > 0 && CustomKeys(resource).Any(k => ClassOf(resource, k) == "salary");

    /// <summary>The fields of a resource the administrators made pay, custom ones included. A field the product itself classes as salary is never among them: a class can only be given where there was none.</summary>
    public IReadOnlyCollection<string> PayKeys(string resource) =>
        _classes.Count == 0 ? [] : [.. _classes.Where(c => c.Key.Resource == resource && c.Value == "salary").Select(c => c.Key.Key)];

    /// <summary>The product's own fields of a resource that the administrators gave any class (R-3202), a custom field not included.</summary>
    public IReadOnlyCollection<string> KeysOf(string resource) =>
        _classes.Count == 0 ? [] : [.. _classes.Keys.Where(k => k.Resource == resource && !k.Key.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal)).Select(k => k.Key)];

    /// <summary>These classes with those of the fields that keep a copy of a classed value (R-3202); a copy that has a class of its own keeps it.</summary>
    public FieldClassOverlay With(FieldCopies copies)
    {
        ArgumentNullException.ThrowIfNull(copies);
        var all = _classes.ToDictionary(c => c.Key, c => c.Value);
        foreach (var copy in copies.All)
        {
            if (_classes.TryGetValue((copy.Resource, copy.Key), out var given) && (!all.TryGetValue((copy.CopyResource, copy.CopyKey), out var has) || (!_classes.ContainsKey((copy.CopyResource, copy.CopyKey)) && Stricter(given, has))))
            {
                all[(copy.CopyResource, copy.CopyKey)] = given;
            }
        }

        return all.Count == _classes.Count ? this : new FieldClassOverlay(all);

        // One column may keep the values of several fields: it takes the class fewest people may read.
        static bool Stricter(string a, string b) => Array.IndexOf(ByReach, a) > Array.IndexOf(ByReach, b);
    }

    private static readonly string[] ByReach = ["personal", "restricted", "salary"];

    /// <summary>The catalogue's fields with the administrators' classes in place where <see cref="MayGive"/> allows them.</summary>
    public IReadOnlyList<FieldInfo> Apply(FieldCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (_classes.Count == 0)
        {
            return catalog.DesignFields;
        }

        return _applied.GetOrAdd(catalog, c => [.. c.DesignFields.Select(f =>
            ClassOf(c.Resource, f.Key) is { } given && MayGive(f.FieldClass, given) && !f.IsCustom ? f with { FieldClass = given, DesignClass = f.FieldClass } : f)]);
    }
}

/// <summary>A field that keeps a copy of another table's value (R-3202).</summary>
public sealed record FieldCopy(string Resource, string Key, string CopyResource, string CopyKey);

/// <summary>
/// The fields of all modules that keep a copy of another table's value, such as the old value of a bulk change (R-3202; FR-ADM-SEC-05): the class a customer gives the original holds for the copy, on every page,
/// file and change history alike. Both hosts register it; the settings snapshot applies it.
/// </summary>
public sealed record FieldCopies(IReadOnlyList<FieldCopy> All)
{
    /// <summary>The tables whose rows each say which field they copy (R-3251): a row is judged by that field, not by the strictest class any of them has.</summary>
    public IReadOnlyList<RowCopies> ByRow { get; init; } = [];
}

/// <summary>A table whose rows copy one field each, named by the row, such as the items of a bulk change (R-3251).</summary>
/// <param name="CopyResource">The table with the copies.</param>
/// <param name="CopyKeys">Its columns that hold the value.</param>
/// <param name="Resource">The table the values come from.</param>
/// <param name="Rows">The rows of the table (an <c>Expression&lt;Func&lt;T, bool&gt;&gt;</c>) that copy one of the fields named.</param>
public sealed record RowCopies(string CopyResource, IReadOnlyList<string> CopyKeys, string Resource, Func<IReadOnlyCollection<string>, IScopeQuerySource, LambdaExpression> Rows);

/// <summary>What the caller may not read of the fields a customer classed, for an answer that does not go row by row (R-3202).</summary>
public static class ClosedFields
{
    /// <summary>
    /// The product's own fields of the table that the customer classed and the caller may not read on every row (of the company, when one is named). Empty, and nothing looked up, without such a class. For sums,
    /// counts and answers that mix the rows of many people: a role that opens the field on some rows only does not open it there.
    /// </summary>
    public static async ValueTask<IReadOnlySet<string>> ClosedAsync(this IFieldAccess fields, FieldCatalog catalog, bool isScoped, Guid? companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(catalog);
        if (FieldClassOverlay.Current?.KeysOf(catalog.Resource) is not { Count: > 0 } keys)
        {
            return System.Collections.Frozen.FrozenSet<string>.Empty;
        }

        var map = companyId is null
            ? await fields.ForEveryRowGrantedAsync(catalog, isScoped, catalog.Resource + ".read", catalog.Resource, cancellationToken).ConfigureAwait(false)
            : await fields.ForEveryRowAsync(catalog, isScoped, "read", companyId, cancellationToken).ConfigureAwait(false);
        return keys.Where(k => map?.Shows(k) != true).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The same for a table that has no read permission of its own: the roles count that grant the first of <paramref name="readWith"/> the caller holds, on every row of <paramref name="scopeResource"/>.</summary>
    public static async ValueTask<IReadOnlySet<string>> ClosedAsync(
        this IFieldAccess fields, FieldCatalog catalog, bool isScoped, IPermissionChecker permissions, string scopeResource, IReadOnlyList<string> readWith, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(readWith);
        if (FieldClassOverlay.Current?.KeysOf(catalog.Resource) is not { Count: > 0 } keys)
        {
            return System.Collections.Frozen.FrozenSet<string>.Empty;
        }

        foreach (var permission in readWith)
        {
            if (await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
            {
                var map = await fields.ForEveryRowGrantedAsync(catalog, isScoped, permission, scopeResource, cancellationToken).ConfigureAwait(false);
                return keys.Where(k => map?.Shows(k) != true).ToHashSet(StringComparer.Ordinal);
            }
        }

        return keys.ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// The fields a customer's administrators made pay, while the request comes from a phone that has not passed the check of pay (R-3190; FR-HRM-MSEC-09, MOB-81, FR-ADM-SEC-05): hidden for the field rules, so
/// every page that asks them leaves the value out, and not editable. Empty for a browser, a job, an API client and a phone after the check. The product's own salary fields are not among them: the addresses
/// that show those ask the check themselves.
/// </summary>
public interface IPhoneFieldClosure
{
    /// <summary>Whether a field was closed in this request: a refusal to edit then asks the phone for the check instead of saying that the person may not.</summary>
    bool Closed { get; }

    /// <summary>
    /// The request decides what another person asked for (an approval): the values come from what is stored, none from the phone, so saving them loses nothing the phone was not shown (R-2684: a request stays
    /// open to a decision).
    /// </summary>
    bool Deciding { get; set; }

    ValueTask<IReadOnlyCollection<string>> ClosedAsync(string resource, CancellationToken cancellationToken);

    /// <summary>
    /// What the address in progress leaves out of its answer although its service does not ask the field rules (R-3202), by table; a browser's request included. The save guard refuses to change or empty such a
    /// value; the field rules know nothing of it, because a service that asks them judges row by row.
    /// </summary>
    IDictionary<string, IReadOnlyCollection<string>> LeftOut { get; }
}

/// <summary>A request would have changed or emptied a stored value it was not shown (R-3190, R-3202): nothing is saved. A phone that has not passed the check of pay is asked for it; anybody else is told that the field is not theirs to change.</summary>
public sealed class HiddenPayChangedException : Exception
{
    public HiddenPayChangedException()
    {
    }

    public HiddenPayChangedException(string message)
        : base(message)
    {
    }

    public HiddenPayChangedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
