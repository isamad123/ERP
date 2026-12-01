using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.SelfService;

namespace Erp.UnitTests.SelfService;

/// <summary>The pure rules and manifests of the employee portal (slice S1.26a).</summary>
public sealed class SelfServiceUnitTests
{
    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Erp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public void FR_HRM_EMP_08_the_default_setting_applies_contact_details_at_once_and_waits_for_HR_on_address_dependents_and_marital_status()
    {
        var modes = SelfServiceRules.Modes(ChangeKinds.SettingDefault);
        Assert.Equal(ChangeModes.Direct, modes[ChangeKinds.Contact]);
        Assert.Equal(ChangeModes.Direct, modes[ChangeKinds.EmergencyContact]);
        Assert.Equal(ChangeModes.Approval, modes[ChangeKinds.Address]);
        Assert.Equal(ChangeModes.Approval, modes[ChangeKinds.Dependent]);
        Assert.Equal(ChangeModes.Approval, modes[ChangeKinds.MaritalStatus]);
        Assert.Equal(ChangeKinds.All.Count * 2, ChangeKinds.SettingChoices.Count);
    }

    [Fact]
    public void FR_HRM_EMP_08_a_kind_that_is_not_listed_is_not_allowed_a_bad_entry_is_ignored_and_the_stricter_of_two_entries_wins()
    {
        var modes = SelfServiceRules.Modes(["contact:direct", "address:direct", "address:approval", "salary:direct", "marital_status", null, "dependent:never"]);
        Assert.Equal(ChangeModes.Direct, modes[ChangeKinds.Contact]);
        Assert.Equal(ChangeModes.Approval, modes[ChangeKinds.Address]);
        Assert.Equal(ChangeModes.NotAllowed, modes[ChangeKinds.EmergencyContact]);
        Assert.Equal(ChangeModes.NotAllowed, modes[ChangeKinds.MaritalStatus]);
        Assert.Equal(ChangeModes.NotAllowed, modes[ChangeKinds.Dependent]);
        Assert.False(modes.ContainsKey("salary"));
        Assert.All(SelfServiceRules.Modes([]).Values, m => Assert.Equal(ChangeModes.NotAllowed, m));
    }

    [Fact]
    public void FR_HRM_EMP_08_a_summary_lists_the_readable_values_and_nests_an_address()
    {
        using var doc = JsonDocument.Parse("""{"kind":"current","address":{"line1":"12 Garden Road","city":"Karachi"},"count":3}""");
        Assert.Equal("kind: current; address: 12 Garden Road, Karachi; count: 3", SelfServiceRules.Summary(ChangeKinds.Address, doc.RootElement));
        using var text = JsonDocument.Parse("\"x\"");
        Assert.Equal(string.Empty, SelfServiceRules.Summary(ChangeKinds.Address, text.RootElement));
    }

    [Fact]
    public void FR_HRM_SSP_12_every_portal_text_is_in_english_and_urdu_and_the_declared_permissions_events_setting_option_list_and_document_type_exist()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/SelfService/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "selfservice.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "selfservice.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(SelfServicePermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));

        var sources = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => f.Contains("SelfService", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));
        var used = sources.SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.(?:ssp|me)\\.[a-z_]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));

        var access = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");
        var declared = File.ReadAllText(Path.Combine(access, "permissions.json"));
        Assert.All(SelfServicePermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));

        using var catalogue = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "notification-events.json")));
        foreach (var code in new[] { SelfServiceNames.ChangeDecided, SelfServiceNames.ServiceUpdated })
        {
            var entry = catalogue.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == code);
            Assert.Matches(@"\p{IsArabic}", entry.GetProperty("texts").GetProperty("ur").GetProperty("title").GetString()!);
        }

        using var lists = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "option-lists.json")));
        var kinds = lists.RootElement.GetProperty("lists").EnumerateArray().Single(l => l.GetProperty("code").GetString() == SelfServiceNames.ServiceKindsList);
        var items = kinds.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("code").GetString()!);
        Assert.Equal("salary_certificate", items["salary_certificate"].GetProperty("attributes").GetProperty("letterType").GetString());
        Assert.Equal("experience", items["experience_letter"].GetProperty("attributes").GetProperty("letterType").GetString());
        Assert.False(items["other"].GetProperty("attributes").TryGetProperty("letterType", out _));

        // The change request's route has the requester and the subject (the same person) out of it: HR decides (FR-XM-32).
        using var workflow = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "workflow.json")));
        var type = workflow.RootElement.GetProperty("document_types").EnumerateArray().Single(d => d.GetProperty("code").GetString() == SelfServiceNames.ChangeDocumentType);
        Assert.Equal("employee", type.GetProperty("subject_fields")[0].GetString());
        Assert.Equal("hr_admin", type.GetProperty("default_route").GetProperty("steps")[0].GetProperty("approver").GetProperty("role").GetString());

        // Every default entry of the setting is one of its choices.
        var settings = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml"));
        Assert.Contains("hrm.ssp.changeable_fields", settings, StringComparison.Ordinal);
        Assert.All(ChangeKinds.SettingDefault, d => Assert.Contains(d, ChangeKinds.SettingChoices));
    }
}
