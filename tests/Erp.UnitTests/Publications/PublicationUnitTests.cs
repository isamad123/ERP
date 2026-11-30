using System.Text.Json;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Contracts.Publications;

namespace Erp.UnitTests.Publications;

/// <summary>Publication rules and manifests (slice S1.24c; FR-HRM-DOC-06, FR-XM-05).</summary>
public sealed class PublicationUnitTests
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

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData(9, 10, 90.0)]
    [InlineData(1, 3, 33.3)]
    [InlineData(2, 3, 66.7)]
    [InlineData(0, 0, 0.0)]
    [InlineData(10, 10, 100.0)]
    public void FR_HRM_DOC_06_the_acceptance_percent_has_one_decimal_and_an_empty_audience_is_zero(int accepted, int audience, double expected) =>
        Assert.Equal((decimal)expected, PublicationRules.Percent(accepted, audience));

    [Fact]
    public void FR_HRM_DOC_06_reminders_go_one_per_interval_after_the_person_joined_the_audience()
    {
        var added = new DateOnly(2026, 3, 1);
        int[] days = [7, 14];
        Assert.False(PublicationRules.ReminderDue(added, added.AddDays(6), 0, days));
        Assert.True(PublicationRules.ReminderDue(added, added.AddDays(7), 0, days));
        Assert.False(PublicationRules.ReminderDue(added, added.AddDays(8), 1, days));
        Assert.True(PublicationRules.ReminderDue(added, added.AddDays(14), 1, days));
        Assert.False(PublicationRules.ReminderDue(added, added.AddDays(90), 2, days)); // all intervals used
        Assert.False(PublicationRules.ReminderDue(added, added.AddDays(90), 0, []));
        Assert.Equal([3, 7, 14], PublicationRules.NormalizeDays([14, 7, 7, 0, 3, 400]));
    }

    [Fact]
    public void FR_HRM_DOC_06_an_audience_rule_may_use_location_branch_grade_employee_type_and_unit_only()
    {
        Assert.Null(PublicationRules.ParseRule(Json("""{"conditions":[{"attribute":"employee_type","operator":"in","values":["permanent"]}]}""")).Error);
        Assert.Null(PublicationRules.ParseRule(null).Error);
        Assert.NotNull(PublicationRules.ParseRule(Json("""{"conditions":[{"attribute":"salary","operator":"in","values":["1"]}]}""")).Error);
    }

    [Fact]
    public void FR_HRM_DOC_06_codes_titles_and_files_are_checked()
    {
        Assert.True(PublicationRules.CodeOk("code-of_conduct1"));
        Assert.False(PublicationRules.CodeOk("Code Of Conduct"));
        Assert.False(PublicationRules.CodeOk(string.Empty));
        Assert.False(PublicationRules.CodeOk(new string('a', 41)));
        Assert.True(PublicationRules.TitleOk(new Dictionary<string, string> { ["ur"] = "ضابطہ" }));
        Assert.False(PublicationRules.TitleOk(new Dictionary<string, string> { ["en"] = "  " }));
        Assert.True(PublicationRules.IsPdf(new PublicationFile("a.pdf", "%PDF-1.7\n"u8.ToArray())));
        Assert.False(PublicationRules.IsPdf(new PublicationFile("a.pdf", "MZ...."u8.ToArray())));
    }

    [Fact]
    public void FR_HRM_DOC_06_the_publication_texts_exist_in_both_languages_for_every_error_and_permission()
    {
        var folder = Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Contracts/Publications/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "publications.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "publications.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(PublicationPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        var errors = typeof(PublicationErrors).GetFields().Select(f => (string)f.GetRawConstantValue()!);
        Assert.All(errors, key => Assert.True(en.ContainsKey(key), key));
    }

    [Fact]
    public void FR_HRM_DOC_06_every_publication_permission_is_declared_and_the_events_have_notification_texts()
    {
        var permissions = File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.All(PublicationPermissions.HandWritten, c => Assert.Contains($"\"{c}\"", permissions, StringComparison.Ordinal));
        var events = File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/notification-events.json"));
        Assert.Contains($"\"{PublicationEvents.Published}\"", events, StringComparison.Ordinal);
        Assert.Contains($"\"{PublicationEvents.Reminder}\"", events, StringComparison.Ordinal);
        var jobs = File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/jobs.json"));
        Assert.Contains($"\"{PublicationEvents.DailyJob}\"", jobs, StringComparison.Ordinal);
    }
}
