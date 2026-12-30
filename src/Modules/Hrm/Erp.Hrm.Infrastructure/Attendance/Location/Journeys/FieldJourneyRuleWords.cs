using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>One condition of a rule in words: the text key of "what is compared and how" and the names of the values in each language.</summary>
internal sealed record FieldJourneyRuleLine(string Label, IReadOnlyDictionary<string, string> Names);

/// <summary>
/// The conditions of an assignment's rule in words, for the second person who approves it and for the list (review S1.81 M3, R-1995): a rule goes on taking in new people without a new
/// approval, so whoever approves it has to read what it says. A value whose record is gone is shown by its id or code, never left out.
/// </summary>
internal sealed class FieldJourneyRuleWords(HrmDbContext db, IOrgStructure org, ICustomFieldCatalog customFields, Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists)
{
    private static readonly string[] Languages = ["en", "ur"];

    public async Task<IReadOnlyList<FieldJourneyRuleLine>> LinesAsync(PolicyRule rule, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var names = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var grades = PolicyRules.Ids(rule, PolicyRules.Grade).Distinct().ToList();
        foreach (var grade in grades.Count == 0 ? [] : await db.Set<Grade>().AsNoTracking().Where(g => grades.Contains(g.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            names[grade.Id.ToString()] = PolicyAttributeReader.Names(grade.NameI18n);
        }

        foreach (var (attribute, kind) in new[] { (PolicyRules.Unit, OrgRecordKind.OrgUnit), (PolicyRules.Branch, OrgRecordKind.Branch), (PolicyRules.Location, OrgRecordKind.Location) })
        {
            var ids = PolicyRules.Ids(rule, attribute).Distinct().ToList();
            foreach (var record in ids.Count == 0 ? [] : await org.FindAsync(kind, ids, ct).ConfigureAwait(false))
            {
                names[record.Id.ToString()] = record.Name;
            }
        }

        foreach (var type in await EmploymentKinds.TypesAsync(optionLists, true, ct).ConfigureAwait(false))
        {
            names[type.Code] = type.Name;
        }

        var custom = rule.Conditions.Any(c => c.Attribute == PolicyRules.Custom) ? await customFields.FieldsAsync(PolicyWriter.EntityType, ct).ConfigureAwait(false) : [];
        return [.. rule.Conditions.Select(c => Line(c, names, custom.FirstOrDefault(f => f.FieldKey == c.Field)))];
    }

    private static FieldJourneyRuleLine Line(PolicyCondition c, Dictionary<string, IReadOnlyDictionary<string, string>> names, CustomFieldInfo? field)
    {
        var words = Languages.ToDictionary(l => l, l =>
        {
            var values = string.Join(l == "ur" ? "، " : ", ", c.Values.Select(v => Value(c, v, names, field, l)));
            return c.Attribute == PolicyRules.Custom ? $"{(field is null ? c.Field : Pick(field.Label.En, field.Label.Ur, l)) ?? c.Field}: {values}" : values;
        }, StringComparer.Ordinal);
        return new FieldJourneyRuleLine($"hrm.field_journey.rule.{(c.SubUnits ? "unit_and_below" : c.Attribute)}.{c.Operator}", words);
    }

    private static string Value(PolicyCondition c, JsonElement value, Dictionary<string, IReadOnlyDictionary<string, string>> names, CustomFieldInfo? field, string language)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        return (c.Attribute == PolicyRules.Custom ? field?.Options.FirstOrDefault(o => o.Code == text) is { } option ? Pick(option.Label.En, option.Label.Ur, language) : null
            : names.TryGetValue(text, out var name) ? Pick(name.GetValueOrDefault("en"), name.GetValueOrDefault("ur"), language) : null) ?? text;
    }

    private static string? Pick(string? en, string? ur, string language) => language == "ur" && !string.IsNullOrEmpty(ur) ? ur : string.IsNullOrEmpty(en) ? null : en;
}
