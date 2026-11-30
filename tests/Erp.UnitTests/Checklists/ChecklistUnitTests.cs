using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Contracts.Checklists;

namespace Erp.UnitTests.Checklists;

/// <summary>The pure rules of checklists (slice S1.25a; FR-HRM-ONB-01, ONB-04): due dates, reminder stages, template checks, progress, texts and manifests.</summary>
public sealed class ChecklistUnitTests
{
    private static readonly DateOnly Joining = new(2026, 3, 2);
    private static readonly JsonElement Everyone = JsonDocument.Parse("""{"conditions":[]}""").RootElement.Clone();
    private static readonly int[] Leads31 = [3, 1];

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Erp.sln");
    }

    private static TemplateItemWrite Item(string kind = "employee", Guid? role = null, int offset = 0, bool clearance = false, string? title = "Task") =>
        new(null, null, title is null ? null : new Dictionary<string, string> { ["en"] = title }, kind, role, offset, clearance);

    private static TemplateWrite Template(string? code = "T1", string? kind = "onboarding", JsonElement? rule = null, params TemplateItemWrite[] items) =>
        new(Guid.NewGuid(), code, new Dictionary<string, string> { ["en"] = "Template" }, kind, rule ?? Everyone, null, items, null);

    [Theory]
    [InlineData(0, "2026-03-02")]
    [InlineData(3, "2026-03-05")]
    [InlineData(30, "2026-04-01")]
    [InlineData(-2, "2026-02-28")]
    public void FR_HRM_ONB_01_an_item_is_due_the_offset_in_days_from_the_anchor_date(int offset, string due) =>
        Assert.Equal(DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), ChecklistRules.DueDate(Joining, offset));

    [Theory]
    [InlineData("2026-03-01", null)] // four days early: no stage has begun
    [InlineData("2026-03-02", "before:3")]
    [InlineData("2026-03-03", "before:3")]
    [InlineData("2026-03-04", "before:1")]
    [InlineData("2026-03-05", "due")]
    [InlineData("2026-03-06", "overdue")]
    [InlineData("2026-04-30", "overdue")]
    public void FR_HRM_ONB_01_an_item_due_on_the_fifth_is_in_the_stage_its_date_has_reached(string today, string? stage) =>
        Assert.Equal(stage, ChecklistRules.StageOn(new DateOnly(2026, 3, 5), DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture), Leads31));

    [Fact]
    public void FR_HRM_ONB_01_a_stage_goes_once_a_late_checklist_gets_the_nearest_stage_only_and_a_removed_lead_does_not_repeat_later_stages()
    {
        Assert.True(ChecklistRules.IsNew("before:3", null, Leads31));
        Assert.False(ChecklistRules.IsNew("before:3", "before:3", Leads31));
        Assert.True(ChecklistRules.IsNew("before:1", "before:3", Leads31));
        Assert.True(ChecklistRules.IsNew("due", "before:1", Leads31));
        Assert.True(ChecklistRules.IsNew("overdue", "due", Leads31));
        Assert.False(ChecklistRules.IsNew("overdue", "overdue", Leads31));
        Assert.False(ChecklistRules.IsNew(null, null, Leads31));
        Assert.True(ChecklistRules.IsNew("overdue", null, Leads31)); // met late: one notice, not one for each missed stage
        Assert.False(ChecklistRules.IsNew("due", "overdue", Leads31)); // never goes back
        Assert.True(ChecklistRules.IsNew("due", "before:7", Leads31)); // the setting changed and the last stage is no longer listed: treated as none
        Assert.Equal(["before:3", "before:1", "due", "overdue"], ChecklistRules.Stages(Leads31).Select(s => s.Stage));
        Assert.Equal(["before:7", "before:2", "due", "overdue"], ChecklistRules.Stages([2, 7, 2, 0, -1]).Select(s => s.Stage));
    }

    [Fact]
    public void FR_HRM_ONB_01_the_reminder_days_setting_keeps_valid_numbers_largest_first()
    {
        Assert.Equal([14, 3, 1], ChecklistRules.Leads(["1", "14", "x", "3", "3", "0", "-2", "400"]));
        Assert.Empty(ChecklistRules.Leads([]));
    }

    [Fact]
    public void FR_HRM_ONB_01_a_valid_template_has_no_problems_and_each_mistake_is_named_on_its_field()
    {
        var role = Guid.NewGuid();
        Assert.Empty(ChecklistRules.CheckTemplate(Template(items: [Item(), Item("it", role, 5), Item("manager", null, -1)]), isNew: true));
        Assert.Empty(ChecklistRules.CheckTemplate(Template(kind: "offboarding", items: [Item("finance", role, 0, clearance: true)]), isNew: true));

        Assert.Contains("code", ChecklistRules.CheckTemplate(Template(code: " ", items: [Item()]), isNew: true).Keys);
        Assert.DoesNotContain("code", ChecklistRules.CheckTemplate(Template(code: null, items: [Item()]), isNew: false).Keys);
        Assert.Contains("kind", ChecklistRules.CheckTemplate(Template(kind: "other", items: [Item()]), isNew: true).Keys);
        Assert.Contains("items", ChecklistRules.CheckTemplate(Template(), isNew: true).Keys);
        Assert.Contains("items", ChecklistRules.CheckTemplate(Template(items: [.. Enumerable.Repeat(Item(), 101)]), isNew: true).Keys);
        Assert.Contains("items[0].title", ChecklistRules.CheckTemplate(Template(items: [Item(title: null)]), isNew: true).Keys);
        Assert.Contains("items[0].ownerKind", ChecklistRules.CheckTemplate(Template(items: [Item("everyone")]), isNew: true).Keys);
        Assert.Contains("items[1].ownerRoleId", ChecklistRules.CheckTemplate(Template(items: [Item(), Item("it")]), isNew: true).Keys);
        Assert.Contains("items[0].dueOffsetDays", ChecklistRules.CheckTemplate(Template(items: [Item(offset: 366)]), isNew: true).Keys);
        Assert.Contains("items[0].isClearance", ChecklistRules.CheckTemplate(Template(items: [Item(clearance: true)]), isNew: true).Keys);
        var badRule = JsonDocument.Parse("""{"conditions":[{"attribute":"shoe_size","operator":"equals","values":["9"]}]}""").RootElement.Clone();
        Assert.Contains("appliesRule", ChecklistRules.CheckTemplate(Template(rule: badRule, items: [Item()]), isNew: true).Keys);
        var goodRule = JsonDocument.Parse("""{"conditions":[{"attribute":"employee_type","operator":"in","values":["permanent"]}]}""").RootElement.Clone();
        Assert.Empty(ChecklistRules.CheckTemplate(Template(rule: goodRule, items: [Item()]), isNew: true));
        Assert.Contains("name", ChecklistRules.CheckTemplate(Template(items: [Item()]) with { Name = new Dictionary<string, string> { ["ur"] = "سانچہ" } }, isNew: true).Keys);
    }

    [Fact]
    public void FR_HRM_ONB_04_progress_counts_closed_items_and_open_ones_past_their_date()
    {
        var today = new DateOnly(2026, 3, 10);
        var progress = ChecklistRules.Progress(
            [("done", today.AddDays(-5)), ("waived", today), ("not_applicable", today.AddDays(1)), ("pending", today.AddDays(-1)), ("pending", today), ("pending", today.AddDays(2))], today);
        Assert.Equal(new ChecklistProgress(6, 3, 1), progress);
        Assert.Equal(new ChecklistProgress(0, 0, 0), ChecklistRules.Progress([], today));
    }

    [Fact]
    public void FR_HRM_ONB_01_a_title_is_shown_in_the_readers_language_else_english_else_any()
    {
        var both = new Dictionary<string, string> { ["en"] = "Laptop", ["ur"] = "لیپ ٹاپ" };
        Assert.Equal("لیپ ٹاپ", ChecklistRules.TitleIn(both, "ur"));
        Assert.Equal("Laptop", ChecklistRules.TitleIn(both, "fr"));
        Assert.Equal("Laptop", ChecklistRules.TitleIn(new Dictionary<string, string> { ["en"] = "Laptop", ["ur"] = "" }, "ur"));
        Assert.Equal("لیپ ٹاپ", ChecklistRules.TitleIn(new Dictionary<string, string> { ["ur"] = "لیپ ٹاپ" }, "en"));
        Assert.Equal(string.Empty, ChecklistRules.TitleIn(new Dictionary<string, string>(), "en"));
    }

    [Fact]
    public void FR_HRM_ONB_01_every_checklist_text_is_in_english_and_urdu_and_the_declared_permissions_events_job_and_settings_are_described()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Checklists/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "checklists.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "checklists.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var used = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.checklists\\.[a-z_]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
        Assert.All(ChecklistPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));

        var access = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");
        var declared = File.ReadAllText(Path.Combine(access, "permissions.json"));
        Assert.All(ChecklistPermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));

        // Every event raised is in the notification catalogue (English and Urdu) and the job is in the job manifest, with the two settings.
        using var catalogue = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "notification-events.json")));
        foreach (var code in new[] { ChecklistEvents.TaskAssigned, ChecklistEvents.Reminder, ChecklistEvents.Overdue, ChecklistEvents.Completed })
        {
            var entry = catalogue.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == code);
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("texts").GetProperty("en").GetProperty("title").GetString()));
            Assert.Matches(@"\p{IsArabic}", entry.GetProperty("texts").GetProperty("ur").GetProperty("title").GetString()!);
        }

        Assert.Contains("\"" + ChecklistEvents.RemindersJob + "\"", File.ReadAllText(Path.Combine(access, "jobs.json")), StringComparison.Ordinal);
        var settings = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml"));
        Assert.Contains("hrm.onb.auto_create", settings, StringComparison.Ordinal);
        Assert.Contains("hrm.onb.reminder_days", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_ONB_01_the_baseline_roles_let_everyone_work_their_own_tasks_and_only_HR_keep_templates_and_waive()
    {
        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        string[] Of(string code) => [.. roles.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        foreach (var code in new[] { "employee", "line_manager", "hr_admin" })
        {
            Assert.Contains(ChecklistPermissions.ItemsRead, Of(code));
            Assert.Contains(ChecklistPermissions.ItemsUpdate, Of(code));
            Assert.Contains(ChecklistPermissions.ChecklistsRead, Of(code));
        }

        string[] hrOnly = [ChecklistPermissions.ItemsWaive, ChecklistPermissions.TemplatesCreate, ChecklistPermissions.TemplatesUpdate, ChecklistPermissions.TemplatesDelete, ChecklistPermissions.ChecklistsCreate, ChecklistPermissions.ChecklistsUpdate];
        Assert.All(hrOnly, p => Assert.Contains(p, Of("hr_admin")));
        Assert.All(hrOnly, p => Assert.DoesNotContain(p, Of("employee")));
        Assert.All(hrOnly, p => Assert.DoesNotContain(p, Of("line_manager")));
        Assert.DoesNotContain("hrm.checklist_template_items.read", Of("hr_admin")); // template items are read with their template
    }
}
