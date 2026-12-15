using System.Text.Json;

namespace Erp.Hrm.Application.SelfService;

/// <summary>How a kind of change is handled (setting <c>hrm.ssp.changeable_fields</c>; slice S1.26 ruling Q1).</summary>
public static class ChangeModes
{
    public const string Direct = "direct";
    public const string Approval = "approval";
    public const string NotAllowed = "not_allowed";
}

/// <summary>The kinds of change an employee may ask for (slice S1.26a). A kind not listed by the setting is not allowed.</summary>
public static class ChangeKinds
{
    public const string Contact = "contact";
    public const string EmergencyContact = "emergency_contact";
    public const string Address = "address";
    public const string Dependent = "dependent";
    public const string MaritalStatus = "marital_status";

    /// <summary>The profile photo (slice S1.68c, R-1111): not a kind of the setting list; its mode comes from <c>hrm.ssp.photo_requires_approval</c>. Asked from the phone app only.</summary>
    public const string Photo = "photo";

    public static IReadOnlyList<string> All { get; } = [Contact, EmergencyContact, Address, Dependent, MaritalStatus];

    /// <summary>Every kind a request may name: the kinds of the setting list and the photo.</summary>
    public static IReadOnlyList<string> Accepted { get; } = [.. All, Photo];

    /// <summary>The setting's entries: <c>kind:direct</c> or <c>kind:approval</c>, every kind in both forms.</summary>
    public static IReadOnlyList<string> SettingChoices { get; } = [.. All.SelectMany(k => new[] { $"{k}:{ChangeModes.Direct}", $"{k}:{ChangeModes.Approval}" })];

    /// <summary>The default of the setting: contact details and emergency contacts apply at once; address, dependents and marital status wait for HR (ruling Q1).</summary>
    public static IReadOnlyList<string> SettingDefault { get; } =
    [
        "contact:direct", "emergency_contact:direct", "address:approval", "dependent:approval", "marital_status:approval",
    ];
}

/// <summary>Pure rules of the portal (slice S1.26a).</summary>
public static class SelfServiceRules
{
    /// <summary>Reads the setting's entries into a mode per kind; a kind that is not listed (or listed twice with different modes: the stricter one wins) is not allowed.</summary>
    public static IReadOnlyDictionary<string, string> Modes(IEnumerable<string?> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var modes = ChangeKinds.All.ToDictionary(k => k, _ => ChangeModes.NotAllowed, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var parts = (entry ?? string.Empty).Split(':', 2);
            if (parts.Length != 2 || !modes.ContainsKey(parts[0]) || (parts[1] != ChangeModes.Direct && parts[1] != ChangeModes.Approval))
            {
                continue;
            }

            if (modes[parts[0]] != ChangeModes.Approval)
            {
                modes[parts[0]] = parts[1];
            }
        }

        return modes;
    }

    /// <summary>The text of a proposed value for an approval card and the request list: the readable values, joined, never an id.</summary>
    public static string Summary(string kind, JsonElement proposed)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (kind == ChangeKinds.Photo)
        {
            return "photo"; // never the id of the file
        }

        if (proposed.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var values = new List<string>();
        foreach (var property in proposed.EnumerateObject())
        {
            values.Add(property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Name + ": " + property.Value.GetString(),
                JsonValueKind.Object => property.Name + ": " + string.Join(", ", property.Value.EnumerateObject().Select(p => p.Value.ToString())),
                _ => property.Name + ": " + property.Value,
            });
        }

        return string.Join("; ", values);
    }
}
