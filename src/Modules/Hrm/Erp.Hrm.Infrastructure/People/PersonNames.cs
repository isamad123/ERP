using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Domain.Generated;

namespace Erp.Hrm.Infrastructure.People;

/// <summary>
/// A person's name as one reader of the person's record may see it (R-533, R-601): each part follows its own field rule in the reader's map for that person (hidden
/// parts are left out, masked parts masked). The fields shown unmasked are added to <c>shown</c> for the access log. Used where a hand-written reader shows a person's
/// names as the person's record (org chart and strength cards, the duplicate queue and the duplicate refusal; review H1, M3).
/// </summary>
internal static class PersonNames
{
    public static string? Part(FieldAccessMap access, string field, string? value, ISet<string> shown)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(shown);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        switch (access.Of(field))
        {
            case FieldAccessLevel.Hidden:
                return null;
            case FieldAccessLevel.Masked:
                return FieldShaping.Mask(JsonValue.Create(value))?.GetValue<string>();
            default:
                shown.Add(field);
                return value;
        }
    }

    /// <summary>First, middle and last name as the reader may see them; null when none is shown.</summary>
    public static string? Display(Person person, FieldAccessMap access, ISet<string> shown)
    {
        ArgumentNullException.ThrowIfNull(person);
        var parts = new[] { Part(access, "first_name", person.FirstName, shown), Part(access, "middle_name", person.MiddleName, shown), Part(access, "last_name", person.LastName, shown) }
            .Where(s => s is not null).ToList();
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }
}
