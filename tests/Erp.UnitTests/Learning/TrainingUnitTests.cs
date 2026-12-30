using System.Text.Json;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;

namespace Erp.UnitTests.Learning;

/// <summary>Slice S1.50b (mandatory training, certifications): due dates, rounds, stages, certification state, compliance share, result checks, permissions, texts and roles.</summary>
public sealed class TrainingUnitTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);

    [Fact]
    public void FR_HRM_LND_04_a_joiner_counts_from_the_joining_date_and_a_person_already_employed_from_the_rule_start()
    {
        Assert.Equal(new DateOnly(2026, 12, 1), TrainingRules.Anchor(new DateOnly(2020, 1, 1), Day));
        Assert.Equal(new DateOnly(2026, 12, 10), TrainingRules.Anchor(new DateOnly(2026, 12, 10), Day));
        Assert.Equal(new DateOnly(2026, 12, 31), TrainingRules.DueDate(Day, 30));
        Assert.Equal(Day, TrainingRules.DueDate(Day, 0));
    }

    [Fact]
    public void FR_HRM_LND_04_the_next_round_follows_the_repeat_months_else_the_certification_expiry_else_none()
    {
        Assert.Equal(new DateOnly(2027, 12, 1), TrainingRules.NextDue(Day, 12, new DateOnly(2027, 6, 1)));
        Assert.Equal(new DateOnly(2027, 6, 1), TrainingRules.NextDue(Day, null, new DateOnly(2027, 6, 1)));
        Assert.Null(TrainingRules.NextDue(Day, null, null));
        Assert.Null(TrainingRules.NextDue(Day, null, Day.AddDays(-1))); // an expiry that has passed starts no round
        Assert.Equal(new DateOnly(2027, 1, 31), TrainingRules.NextDue(new DateOnly(2026, 7, 31), 6, null));
    }

    [Fact]
    public void FR_HRM_LND_04_an_item_is_due_until_the_day_after_its_due_date_then_overdue()
    {
        Assert.Equal("due", TrainingRules.OpenStatus(Day, Day));
        Assert.Equal("overdue", TrainingRules.OpenStatus(Day, Day.AddDays(1)));
        Assert.True(TrainingRules.IsOpen("due") && TrainingRules.IsOpen("overdue"));
        Assert.False(TrainingRules.IsOpen("completed") || TrainingRules.IsOpen("waived"));
    }

    [Fact]
    public void FR_HRM_LND_04_reminder_stages_go_before_on_and_after_the_due_date_once_each_and_a_late_item_gets_the_nearest_stage()
    {
        var leads = TrainingRules.Leads(["14", "7", "x", "0", "400"]);
        Assert.Equal([14, 7], leads);
        Assert.Null(TrainingRules.StageOn(Day, Day.AddDays(-20), leads));
        Assert.Equal("before:14", TrainingRules.StageOn(Day, Day.AddDays(-14), leads));
        Assert.Equal("before:7", TrainingRules.StageOn(Day, Day.AddDays(-3), leads));
        Assert.Equal("due", TrainingRules.StageOn(Day, Day, leads));
        Assert.Equal("overdue", TrainingRules.StageOn(Day, Day.AddDays(1), leads));
        Assert.True(TrainingRules.IsNewStage("before:7", "before:14", leads));
        Assert.False(TrainingRules.IsNewStage("before:7", "before:7", leads));
        Assert.False(TrainingRules.IsNewStage("before:14", "due", leads));
        Assert.True(TrainingRules.IsNewStage("overdue", null, leads)); // met late: the nearest stage only
    }

    [Fact]
    public void FR_HRM_LND_05_a_certification_is_valid_expiring_or_expired_and_each_reminder_stage_goes_once()
    {
        Assert.Equal("valid", TrainingRules.CertificationState(Day.AddDays(61), Day, 60));
        Assert.Equal("expiring", TrainingRules.CertificationState(Day.AddDays(60), Day, 60));
        Assert.Equal("expiring", TrainingRules.CertificationState(Day, Day, 60));
        Assert.Equal("expired", TrainingRules.CertificationState(Day.AddDays(-1), Day, 60));
        Assert.Equal("valid", TrainingRules.CertificationState(Day.AddDays(5), Day, 0)); // no lead set: nothing is "expiring"

        var leads = TrainingRules.Leads(["60", "30", "7"]);
        Assert.Null(TrainingRules.CertificationStageOn(Day.AddDays(90), Day, leads));
        Assert.Equal("before:60", TrainingRules.CertificationStageOn(Day.AddDays(45), Day, leads));
        Assert.Equal("before:30", TrainingRules.CertificationStageOn(Day.AddDays(20), Day, leads));
        Assert.Equal("before:7", TrainingRules.CertificationStageOn(Day.AddDays(6), Day, leads));
        Assert.Equal("due", TrainingRules.CertificationStageOn(Day, Day, leads));
        Assert.Equal("expired", TrainingRules.CertificationStageOn(Day.AddDays(-1), Day, leads));
        Assert.True(TrainingRules.IsNewCertificationStage("before:30", [], leads));
        Assert.True(TrainingRules.IsNewCertificationStage("before:7", ["before:30"], leads));
        Assert.False(TrainingRules.IsNewCertificationStage("before:30", ["before:30"], leads));
        Assert.False(TrainingRules.IsNewCertificationStage("before:60", ["before:7"], leads));
        Assert.False(TrainingRules.IsNewCertificationStage(null, [], leads));
    }

    [Fact]
    public void FR_HRM_LND_04_the_compliance_share_counts_completed_over_completed_plus_open_and_waived_items_do_not_count()
    {
        Assert.Equal("50", TrainingRules.CompliancePct(1, 1));
        Assert.Equal("33.33", TrainingRules.CompliancePct(1, 2));
        Assert.Equal("100", TrainingRules.CompliancePct(4, 0));
        Assert.Equal("0", TrainingRules.CompliancePct(0, 3));
        Assert.Null(TrainingRules.CompliancePct(0, 0));
    }

    [Fact]
    public void FR_HRM_LND_05_a_passed_course_that_awards_a_certification_expires_after_its_stated_validity_and_nothing_else_does()
    {
        Assert.Equal(new DateOnly(2027, 12, 1), LearningRules.DefaultExpiry(Day, "Fire warden", 12, "passed"));
        Assert.Equal(new DateOnly(2028, 12, 1), LearningRules.DefaultExpiry(Day, "Fire warden", 24, "completed"));
        Assert.Null(LearningRules.DefaultExpiry(Day, "Fire warden", 12, "attended"));
        Assert.Null(LearningRules.DefaultExpiry(Day, "Fire warden", 12, "failed"));
        Assert.Null(LearningRules.DefaultExpiry(Day, null, 12, "passed"));
        Assert.Null(LearningRules.DefaultExpiry(Day, "Fire warden", null, "passed"));
        Assert.Null(LearningRules.DefaultExpiry(Day, "Fire warden", 0, "passed"));
    }

    [Fact]
    public void FR_HRM_LND_04_a_rule_needs_its_rule_the_days_and_sane_numbers()
    {
        using var rule = JsonDocument.Parse("""{"conditions":[]}""");
        Assert.Empty(TrainingRules.CheckRule(rule.RootElement.Clone(), null, 30, null, null));
        Assert.Empty(TrainingRules.CheckRule(rule.RootElement.Clone(), null, 0, 12, Day));
        Assert.Contains("appliesRule", TrainingRules.CheckRule(null, null, 30, null, null).Keys);
        Assert.Contains("appliesRule", TrainingRules.CheckRule(rule.RootElement.Clone(), "errors.hrm.policy.rule.shape", 30, null, null).Keys);
        Assert.Contains("dueWithinDays", TrainingRules.CheckRule(rule.RootElement.Clone(), null, null, null, null).Keys);
        Assert.Contains("dueWithinDays", TrainingRules.CheckRule(rule.RootElement.Clone(), null, -1, null, null).Keys);
        Assert.Contains("dueWithinDays", TrainingRules.CheckRule(rule.RootElement.Clone(), null, 3651, null, null).Keys);
        Assert.Contains("recurrenceMonths", TrainingRules.CheckRule(rule.RootElement.Clone(), null, 30, 0, null).Keys);
        Assert.Contains("recurrenceMonths", TrainingRules.CheckRule(rule.RootElement.Clone(), null, 30, 241, null).Keys);
    }

    [Fact]
    public void FR_HRM_LND_04_the_new_permissions_events_texts_and_roles_are_in_place()
    {
        var root = RepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var codes = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(new[] { LearningPermissions.ManageRules, LearningPermissions.Waive }, c => Assert.Contains(c, codes));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Learning/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "learning.en.json")))!;
        Assert.All(new[] { LearningPermissions.ManageRules, LearningPermissions.Waive }, c => Assert.True(en.ContainsKey("permissions." + c), c));
        var keys = Directory.EnumerateFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.training\\.[a-z_]+)\"").Select(m => m.Groups[1].Value))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(keys);
        Assert.All(keys, k => Assert.True(en.ContainsKey(k), k));

        // Events are declared with texts in both languages; the daily job is in the manifest; HR holds the rights, the employee only reads.
        var events = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/notification-events.json"))).RootElement.GetProperty("events").EnumerateArray().ToList();
        foreach (var code in new[] { LearningEvents.TrainingDue, LearningEvents.TrainingOverdue, LearningEvents.CertificationExpiring })
        {
            var e = events.Single(x => x.GetProperty("code").GetString() == code);
            Assert.True(e.GetProperty("texts").TryGetProperty("en", out _) && e.GetProperty("texts").TryGetProperty("ur", out _), code);
        }

        var jobs = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/jobs.json"))).RootElement.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("code").GetString()).ToList();
        Assert.Contains(LearningEvents.DailyJob, jobs);
        var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json"))).RootElement.GetProperty("roles").EnumerateArray().ToList();
        List<string> Held(string role) => [.. roles.Single(r => r.GetProperty("code").GetString() == role).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.Contains(LearningPermissions.ManageRules, Held("hr_admin"));
        Assert.Contains(LearningPermissions.Waive, Held("hr_admin"));
        Assert.DoesNotContain(LearningPermissions.ManageRules, Held("employee"));
        Assert.Contains(LearningPermissions.ReadRequirements, Held("employee"));
        Assert.DoesNotContain(LearningPermissions.Waive, Held("line_manager"));
    }

    /// <summary>B165 (G34, R-3875): the newest round of a person and a rule decides; an open one that is not due yet after a completed one is a renewal ahead.</summary>
    [Theory]
    [InlineData("completed", "completed")]
    [InlineData("renewal_ahead", "due", "completed")]
    [InlineData("overdue", "overdue", "completed")]
    [InlineData("due", "due")]
    [InlineData("due", "due", "waived")]
    [InlineData("waived", "waived", "completed")]
    [InlineData("completed", "completed", "overdue")]
    public void G34_FR_HRM_LND_04_where_a_person_stands_is_the_newest_round(string stand, params string[] newestFirst) => Assert.Equal(stand, TrainingRules.StandOf(newestFirst));

    [Fact]
    public void G34_FR_HRM_LND_04_a_round_follows_another_by_its_beginning_and_on_the_same_day_the_open_one_follows_the_completed_one()
    {
        var day = new DateOnly(2032, 1, 10);
        List<string> Order(params (string Name, DateOnly? Anchor, string Status, DateOnly Due)[] rounds) => [.. TrainingRules.NewestFirst(rounds, r => r.Anchor, r => r.Status, r => r.Due).Select(r => r.Name)];
        Assert.Equal(["second", "first"], Order(("first", day, "completed", day.AddDays(365)), ("second", day.AddDays(1), "due", day.AddDays(90))));
        Assert.Equal(["second", "first"], Order(("first", day, "completed", day.AddDays(365)), ("second", day, "due", day.AddDays(90))));
        Assert.Equal(["second", "first"], Order(("first", null, "completed", day), ("second", day, "waived", day)));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
