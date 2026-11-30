using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Contracts.Documents;
using Erp.Kernel.Infrastructure.Metadata;

namespace Erp.UnitTests.Documents;

/// <summary>The pure rules of the employee document vault of slice S1.24a (FR-HRM-DOC-01 to DOC-03): type attributes, dates, reminders, overdue requests, file kinds, texts and the option list manifest.</summary>
public sealed class VaultUnitTests
{
    private static readonly DateOnly Today = new(2026, 3, 2);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Erp.sln");
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void FR_HRM_DOC_01_a_type_reads_its_attributes_with_the_safe_defaults()
    {
        var label = new Dictionary<string, string> { ["en"] = "Passport" };
        var full = VaultRules.TypeOf("passport", label, Json("""{"category":"identity","expires":true,"reminderDays":[7,60,30,30],"fieldClass":"restricted","hrOnly":true,"system":true}"""), true, Guid.NewGuid(), 3);
        Assert.Equal("identity", full.Category);
        Assert.True(full.Expires);
        Assert.Equal([60, 30, 7], full.ReminderDays);
        Assert.True(full.Restricted);
        Assert.True(full.HrOnly);
        Assert.True(full.IsSystem);

        var empty = VaultRules.TypeOf("x", label, Json("{}"), true, Guid.Empty, 1);
        Assert.Equal("other", empty.Category);
        Assert.False(empty.Expires);
        Assert.Null(empty.ReminderDays);
        Assert.Equal("personal", empty.FieldClass); // an unknown class is the guarded one, never "open"
        Assert.False(empty.HrOnly);
        Assert.Equal("restricted", VaultRules.TypeOf("x", label, Json("""{"fieldClass":"public","category":"nonsense"}"""), true, Guid.Empty, 1).FieldClass); // fails closed
        Assert.Equal("other", VaultRules.TypeOf("x", label, Json("""{"category":"nonsense"}"""), true, Guid.Empty, 1).Category);
        Assert.Equal("personal", VaultRules.TypeOf("x", label, default, true, Guid.Empty, 1).FieldClass);
    }

    [Fact]
    public void FR_HRM_DOC_01_the_attributes_written_for_a_type_read_back_the_same()
    {
        var written = JsonSerializer.SerializeToElement(VaultRules.AttributesOf("medical", true, [7, 60, 30], "restricted", true));
        var read = VaultRules.TypeOf("mc", new Dictionary<string, string>(), written, true, Guid.Empty, 1);
        Assert.Equal(("medical", true, "restricted", true), (read.Category, read.Expires, read.FieldClass, read.HrOnly));
        Assert.Equal([60, 30, 7], read.ReminderDays);
        Assert.False(JsonSerializer.SerializeToElement(VaultRules.AttributesOf("other", false, null, "personal", false)).TryGetProperty("reminderDays", out _));
    }

    [Fact]
    public void FR_HRM_DOC_01_a_type_write_is_checked()
    {
        Assert.Empty(VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, "identity", true, [30, 7], "restricted", false, true, 1)));
        Assert.Contains("category", VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, "secret", null, null, null, null, null, 1)).Keys);
        Assert.Contains("fieldClass", VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, null, null, null, "open", null, null, 1)).Keys);
        Assert.Contains("reminderDays", VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, null, null, [1, 2, 3, 4, 5, 6, 7], null, null, null, 1)).Keys);
        Assert.Contains("reminderDays", VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, null, null, [-1], null, null, null, 1)).Keys);
        Assert.Contains("reminderDays", VaultRules.CheckType(new DocumentTypeWrite("c", "C", null, null, null, [400], null, null, null, 1)).Keys);
    }

    [Fact]
    public void FR_HRM_DOC_01_dates_are_in_order_and_a_paper_that_expires_needs_its_expiry_date_when_handed_in()
    {
        Assert.Empty(VaultRules.CheckDates(Today, Today.AddDays(1), true, true));
        Assert.Empty(VaultRules.CheckDates(null, null, true, false)); // an open slot has no dates yet
        Assert.Equal(VaultErrors.DateOrder, VaultRules.CheckDates(Today, Today.AddDays(-1), false, false)["expiryDate"][0]);
        Assert.Equal(VaultErrors.ExpiryRequired, VaultRules.CheckDates(Today, null, true, true)["expiryDate"][0]);
        Assert.Empty(VaultRules.CheckDates(Today, null, false, true));
        Assert.Equal(0, VaultRules.DaysLeft(Today, Today));
        Assert.Equal(-3, VaultRules.DaysLeft(Today.AddDays(-3), Today));
        Assert.Null(VaultRules.DaysLeft(null, Today));
    }

    [Theory]
    [InlineData("requested", -1, true)]
    [InlineData("rejected", -1, true)]
    [InlineData("requested", 0, false)]
    [InlineData("requested", 5, false)]
    [InlineData("submitted", -5, false)]
    [InlineData("verified", -5, false)]
    public void FR_HRM_DOC_02_a_request_is_overdue_only_while_open_and_after_its_due_day(string status, int dueOffset, bool overdue) =>
        Assert.Equal(overdue, VaultRules.IsOverdue(status, Today.AddDays(dueOffset), Today));

    [Fact]
    public void FR_HRM_DOC_02_an_unanswered_request_reminds_the_day_after_the_due_date_and_then_every_interval()
    {
        var due = Today;
        Assert.False(VaultRules.OverdueReminderToday(due, due, 7));
        Assert.False(VaultRules.OverdueReminderToday(due, due.AddDays(-1), 7));
        Assert.True(VaultRules.OverdueReminderToday(due, due.AddDays(1), 7));
        Assert.False(VaultRules.OverdueReminderToday(due, due.AddDays(2), 7));
        Assert.False(VaultRules.OverdueReminderToday(due, due.AddDays(7), 7));
        Assert.True(VaultRules.OverdueReminderToday(due, due.AddDays(8), 7));
        Assert.True(VaultRules.OverdueReminderToday(due, due.AddDays(15), 7));
        Assert.True(VaultRules.OverdueReminderToday(due, due.AddDays(3), 1)); // every day
    }

    [Fact]
    public void FR_HRM_DOC_03_a_reminder_is_due_once_the_expiry_is_within_its_interval_and_a_late_filed_paper_gets_the_nearest_one_only()
    {
        IReadOnlyList<int> intervals = [60, 30, 7];
        var expiry = Today.AddDays(30);
        var none = new HashSet<int>();
        Assert.Equal((null, Array.Empty<int>()), VaultRules.ReminderDue(intervals, Today.AddDays(120), Today, none));
        Assert.Equal(60, VaultRules.ReminderDue(intervals, Today.AddDays(60), Today, none).Announce);
        var late = VaultRules.ReminderDue(intervals, expiry, Today, none);
        Assert.Equal(30, late.Announce);
        Assert.Equal([30, 60], late.Record.Order()); // both recorded, so 60 never comes later
        Assert.Equal((null, Array.Empty<int>()), VaultRules.ReminderDue(intervals, expiry, Today, new HashSet<int> { 60, 30 }));
        Assert.Equal(7, VaultRules.ReminderDue(intervals, Today.AddDays(7), Today, new HashSet<int> { 60, 30 }).Announce);
        Assert.Equal((null, Array.Empty<int>()), VaultRules.ReminderDue(intervals, Today.AddDays(-1), Today, none)); // already expired: no reminder
        Assert.Equal(0, VaultRules.ReminderDue([30, 0], Today, Today, new HashSet<int> { 30 }).Announce); // the day of expiry, interval 0
    }

    [Fact]
    public void FR_HRM_DOC_03_the_interval_setting_is_read_as_numbers_largest_first_with_a_fallback()
    {
        Assert.Equal([60, 30, 7], VaultRules.DaysOfSetting(["7", "60", "30", "30"], [1]));
        Assert.Equal([1], VaultRules.DaysOfSetting(["x", "-3", "9999"], [1]));
        Assert.Equal([1], VaultRules.DaysOfSetting([], [1]));
    }

    [Theory]
    [InlineData("application/pdf", "pdf")]
    [InlineData("APPLICATION/PDF", "pdf")]
    [InlineData("image/jpeg", "jpeg")]
    [InlineData("image/png", "png")]
    [InlineData("text/plain", null)]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", null)]
    public void FR_HRM_DOC_01_only_pdf_jpeg_and_png_are_vault_files(string contentType, string? kind) => Assert.Equal(kind, VaultRules.FileKind(contentType));

    [Fact]
    public void FR_HRM_DOC_01_every_vault_text_is_in_english_and_urdu_and_the_declared_permissions_events_and_jobs_are_described()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Documents/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "documents.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "documents.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var used = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.documents\\.[a-z_]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
        Assert.All(VaultPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));
        var access = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");
        var declared = File.ReadAllText(Path.Combine(access, "permissions.json"));
        Assert.All(VaultPermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));

        // Every event the vault raises is in the notification catalogue with an English and an Urdu text; both jobs are in the job manifest.
        var catalogue = File.ReadAllText(Path.Combine(access, "notification-events.json"));
        string[] events = [VaultEvents.Requested, VaultEvents.Submitted, VaultEvents.Verified, VaultEvents.Rejected, VaultEvents.Overdue, VaultEvents.OverdueHr, VaultEvents.Expiring, VaultEvents.ExpiringHr];
        Assert.All(events, e => Assert.Contains("\"code\": \"" + e + "\"", catalogue, StringComparison.Ordinal));
        var jobs = File.ReadAllText(Path.Combine(access, "jobs.json"));
        Assert.Contains("\"" + VaultEvents.ExpiryJob + "\"", jobs, StringComparison.Ordinal);
        Assert.Contains("\"" + VaultEvents.OverdueJob + "\"", jobs, StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_DOC_01_the_option_list_manifest_ships_the_document_types_as_system_items_with_valid_attributes()
    {
        var lists = OptionListSetup.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access", OptionListSetup.FileName)));
        var list = Assert.Single(lists, l => l.Code == VaultEvents.TypeList); // S1.24b adds hrm.letter_types beside it
        Assert.Equal(list.Items.Count, list.Items.Select(i => i.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(list.Items, i =>
        {
            Assert.Matches("^[a-z0-9][a-z0-9_-]{0,39}$", i.Code);
            Assert.NotNull(i.LabelUr);
            Assert.True(i.Attributes["system"]!.GetValue<bool>());
            var type = VaultRules.TypeOf(i.Code, new Dictionary<string, string>(), JsonSerializer.SerializeToElement(i.Attributes), true, Guid.Empty, 1);
            Assert.Contains(type.Category, VaultRules.Categories);
            Assert.True(type.FieldClass is "personal" or "restricted");
        });
        Assert.Contains(list.Items, i => i.Code == "national_id");
    }
}
