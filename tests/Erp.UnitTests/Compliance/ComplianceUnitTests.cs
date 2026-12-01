using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts.Compliance;

namespace Erp.UnitTests.Compliance;

/// <summary>Pure rules of the compliance calendar and registers (slice S1.46a; FR-HRM-CPL-01, CPL-02, CPL-04). No statutory value appears: every number is the test's own.</summary>
public sealed class ComplianceUnitTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static Recurrence Monthly(int after, int day, int anchor = 1) => new("monthly", anchor, after, day);

    [Theory]
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":1,"dueDay":15}""", true)]
    [InlineData("""{"frequency":"quarterly","anchorMonth":7,"dueMonthsAfter":2,"dueDay":31}""", true)]
    [InlineData("""{"frequency":"annual","anchorMonth":1,"dueMonthsAfter":0,"dueDay":31}""", true)]
    [InlineData("""{"frequency":"weekly","dueMonthsAfter":1,"dueDay":15}""", false)]
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":1}""", false)]
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":13,"dueDay":15}""", false)]
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":0,"dueDay":15}""", false)] // due before the period ends
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":1,"dueDay":0}""", false)]
    [InlineData("""{"frequency":"monthly","anchorMonth":13,"dueMonthsAfter":1,"dueDay":5}""", false)]
    [InlineData("""{"frequency":"monthly","dueMonthsAfter":1,"dueDay":15,"extra":1}""", false)]
    [InlineData("""[1]""", false)]
    public void FR_HRM_CPL_01_a_recurrence_needs_a_known_frequency_and_the_numbers_the_customer_states(string json, bool valid) =>
        Assert.Equal(valid, ComplianceRules.ParseRecurrence(J(json)).Value is not null);

    [Fact]
    public void FR_HRM_CPL_01_monthly_periods_are_due_on_the_stated_day_of_the_month_after_and_the_day_is_clamped_to_the_month_end()
    {
        var periods = ComplianceRules.Periods(Monthly(1, 31), new DateOnly(2027, 2, 1), new DateOnly(2027, 4, 30), null, null);
        Assert.Equal(["2027-01", "2027-02", "2027-03"], periods.Select(p => p.Label));
        Assert.Equal([new DateOnly(2027, 2, 28), new DateOnly(2027, 3, 31), new DateOnly(2027, 4, 30)], periods.Select(p => p.Due));
        Assert.Equal(new DateOnly(2027, 1, 1), periods[0].Start);
        Assert.Equal(new DateOnly(2027, 1, 31), periods[0].End);
    }

    [Fact]
    public void FR_HRM_CPL_01_quarterly_half_yearly_and_annual_periods_follow_the_anchor_month_and_label_by_the_cycle_year()
    {
        var q = ComplianceRules.Periods(new Recurrence("quarterly", 7, 1, 10), new DateOnly(2026, 8, 1), new DateOnly(2027, 8, 31), null, null);
        Assert.Equal(["2026-Q1", "2026-Q2", "2026-Q3", "2026-Q4"], q.Select(p => p.Label)); // cycle year starts in July
        Assert.Equal([new DateOnly(2026, 10, 10), new DateOnly(2027, 1, 10), new DateOnly(2027, 4, 10), new DateOnly(2027, 7, 10)], q.Select(p => p.Due));
        Assert.Equal(new DateOnly(2026, 7, 1), q[0].Start);
        Assert.Equal(new DateOnly(2026, 9, 30), q[0].End);

        var h = ComplianceRules.Periods(new Recurrence("half_yearly", 1, 2, 28), new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), null, null);
        Assert.Equal(["2026-H2", "2027-H1"], h.Select(p => p.Label));

        var a = ComplianceRules.Periods(new Recurrence("annual", 7, 3, 15), new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), null, null);
        Assert.Equal("2026-2027", Assert.Single(a).Label);
        Assert.Equal(new DateOnly(2027, 9, 15), a[0].Due);
        var calendar = ComplianceRules.Periods(new Recurrence("annual", 1, 1, 31), new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), null, null);
        Assert.Equal("2026", Assert.Single(calendar).Label);
    }

    [Fact]
    public void FR_HRM_CPL_01_start_and_end_dates_of_the_obligation_limit_the_periods()
    {
        var r = Monthly(1, 15);
        Assert.Equal(["2027-03", "2027-04"], ComplianceRules.Periods(r, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), new DateOnly(2027, 3, 15), new DateOnly(2027, 4, 2)).Select(p => p.Label));
        Assert.Empty(ComplianceRules.Periods(r, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), new DateOnly(2028, 1, 1), null));
    }

    [Fact]
    public void FR_HRM_CPL_01_lead_days_are_whole_numbers_largest_first_and_a_status_follows_the_due_date()
    {
        Assert.Equal([30, 7], ComplianceRules.ParseLeads(J("[7, 30]")).Value);
        Assert.Empty(ComplianceRules.ParseLeads(null).Value!);
        foreach (var bad in new[] { "[0]", "[91]", "[7, 7]", "[\"7\"]", "[1,2,3,4,5,6,7]", "{}" })
        {
            Assert.NotNull(ComplianceRules.ParseLeads(J(bad)).Error);
        }

        var due = new DateOnly(2027, 5, 15);
        int[] leads = [30, 7];
        Assert.Equal("upcoming", ComplianceRules.StatusOn(due, due.AddDays(-31), leads));
        Assert.Equal("due", ComplianceRules.StatusOn(due, due.AddDays(-30), leads));
        Assert.Equal("due", ComplianceRules.StatusOn(due, due, leads));
        Assert.Equal("overdue", ComplianceRules.StatusOn(due, due.AddDays(1), leads));
        Assert.Equal("upcoming", ComplianceRules.StatusOn(due, due.AddDays(-1), []));
        Assert.Equal("before:30", ComplianceRules.StageOn(due, due.AddDays(-30), leads));
        Assert.Equal("before:7", ComplianceRules.StageOn(due, due.AddDays(-3), leads));
        Assert.Null(ComplianceRules.StageOn(due, due.AddDays(-31), leads));
        Assert.True(ComplianceRules.IsNew("due", "before:7", leads));
        Assert.False(ComplianceRules.IsNew("before:7", "before:7", leads));
    }

    [Fact]
    public void FR_HRM_CPL_02_a_register_chooses_its_columns_from_the_catalogue_of_its_kind()
    {
        Assert.True(ComplianceRules.KnownColumn("muster_roll", "presentDays"));
        Assert.False(ComplianceRules.KnownColumn("muster_roll", "gross")); // no pay column on the attendance register
        Assert.True(ComplianceRules.KnownColumn("wage_register", "net"));
        Assert.True(ComplianceRules.KnownColumn("wage_register", "component:BASIC"));
        Assert.False(ComplianceRules.KnownColumn("wage_register", "component:"));
        Assert.False(ComplianceRules.KnownColumn("wage_register", "presentDays"));
        Assert.False(ComplianceRules.KnownColumn("other", "employeeNo"));
        Assert.Equal(@"A\%B\_C", ComplianceRules.Like("A%B_C"));
    }

    [Fact]
    public void FR_HRM_CPL_01_every_compliance_text_is_in_english_and_urdu_and_the_declared_permissions_event_job_and_setting_are_described()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Compliance/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "compliance.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "compliance.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var used = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.compliance\\.[a-z_]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
        Assert.All(CompliancePermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c) && ur.ContainsKey("permissions." + c), c));

        var access = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access");
        var declared = File.ReadAllText(Path.Combine(access, "permissions.json"));
        Assert.All(CompliancePermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));

        using var catalogue = JsonDocument.Parse(File.ReadAllText(Path.Combine(access, "notification-events.json")));
        foreach (var code in new[] { ComplianceEvents.Due, ComplianceEvents.Overdue })
        {
            var entry = catalogue.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == code);
            Assert.True(entry.GetProperty("texts").TryGetProperty("en", out _) && entry.GetProperty("texts").TryGetProperty("ur", out _), code);
        }

        Assert.Contains("\"" + ComplianceEvents.DailyJob + "\"", File.ReadAllText(Path.Combine(access, "jobs.json")), StringComparison.Ordinal);
        Assert.Contains("hrm.cpl.ahead_days", File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml")), StringComparison.Ordinal);
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
