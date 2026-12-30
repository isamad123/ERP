using System.Text.Json;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;

namespace Erp.UnitTests.Learning;

/// <summary>Slice S1.50a (learning): seats, waitlist order, prerequisites, budget, results; permissions, texts and the approval route.</summary>
public sealed class LearningUnitTests
{
    [Fact]
    public void FR_HRM_LND_02_capacity_10_with_12_requests_leaves_2_on_the_waitlist_in_the_order_they_joined()
    {
        var taken = 0;
        var waiting = new List<WaitingPerson>();
        var t0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 12; i++)
        {
            if (LearningRules.SeatFree(10, taken))
            {
                taken++;
            }
            else
            {
                waiting.Add(new WaitingPerson(Guid.CreateVersion7(t0.AddMinutes(i)), t0.AddMinutes(i)));
            }
        }

        Assert.Equal(10, taken);
        Assert.Equal(2, waiting.Count);
        Assert.Equal(0, LearningRules.SeatsLeft(10, taken));
        Assert.Equal(waiting[0].Id, LearningRules.PromotionOrder(waiting.AsEnumerable().Reverse())[0].Id); // a cancellation promotes the first
        Assert.True(LearningRules.SeatFree(null, 1_000)); // no capacity: no limit
        Assert.Null(LearningRules.SeatsLeft(null, 5));
    }

    [Fact]
    public void FR_HRM_LND_02_a_tie_on_the_waitlist_is_broken_by_the_id_so_every_run_gives_the_same_order()
    {
        var at = DateTimeOffset.UnixEpoch;
        var a = new WaitingPerson(Guid.Parse("00000000-0000-7000-8000-000000000002"), at);
        var b = new WaitingPerson(Guid.Parse("00000000-0000-7000-8000-000000000001"), at);
        Assert.Equal([b.Id, a.Id], LearningRules.PromotionOrder([a, b]).Select(x => x.Id));
    }

    [Theory]
    [InlineData("enrolled", true)]
    [InlineData("completed", true)]
    [InlineData("no_show", true)]
    [InlineData("waitlisted", false)]
    [InlineData("nominated", false)]
    [InlineData("withdrawn", false)]
    public void FR_HRM_LND_02_only_enrolled_and_finished_people_hold_a_seat(string status, bool holds) =>
        Assert.Equal(holds, LearningRules.HoldsSeat(status));

    [Fact]
    public void FR_HRM_LND_02_a_missing_prerequisite_is_named_and_a_completed_one_is_not()
    {
        Assert.Equal(["SAFE-2"], LearningRules.MissingPrerequisites(["safe-1", "SAFE-2"], ["SAFE-1"]));
        Assert.Empty(LearningRules.MissingPrerequisites(["safe-1"], ["SAFE-1", "x"]));
        Assert.Empty(LearningRules.MissingPrerequisites(null, []));
        Assert.Equal(["a", "b"], LearningRules.MissingPrerequisites(["b", " a ", "A", ""], []));
    }

    [Fact]
    public void FR_HRM_LND_02_a_budget_overrun_is_found_only_when_there_is_a_budget_and_a_cost()
    {
        Assert.False(LearningRules.OverBudget(0m, 1_000_000m, 500m)); // 0 means no budget check
        Assert.False(LearningRules.OverBudget(1000m, 400m, 600m)); // exactly the budget is allowed
        Assert.True(LearningRules.OverBudget(1000m, 400m, 600.01m));
        Assert.False(LearningRules.OverBudget(1000m, 2000m, 0m)); // a free course costs nothing
    }

    [Fact]
    public void FR_HRM_LND_03_every_outcome_gives_the_status_of_the_enrolment_and_only_a_person_who_came_has_a_record()
    {
        Assert.Equal("completed", LearningRules.StatusOf("passed"));
        Assert.Equal("completed", LearningRules.StatusOf("completed"));
        Assert.Equal("failed", LearningRules.StatusOf("failed"));
        Assert.Equal("attended", LearningRules.StatusOf("attended"));
        Assert.Equal("no_show", LearningRules.StatusOf("no_show"));
        Assert.All(LearningRules.Outcomes.Where(o => o != "no_show"), o => Assert.True(LearningRules.EarnsRecord(o)));
        Assert.False(LearningRules.EarnsRecord("no_show"));
    }

    [Fact]
    public void FR_HRM_LND_03_a_result_with_a_bad_outcome_attendance_or_score_is_refused_field_by_field()
    {
        Assert.Empty(LearningRules.CheckResult("passed", 0.9m, 80m));
        Assert.Equal(["outcome"], LearningRules.CheckResult("great", null, null).Keys);
        Assert.Equal([LearningRules.Required], LearningRules.CheckResult(null, null, null)["outcome"]);
        Assert.Equal(["attendancePct"], LearningRules.CheckResult("passed", 1.5m, null).Keys);
        Assert.Equal(["score"], LearningRules.CheckResult("passed", null, -1m).Keys);
        Assert.Equal(["hours"], LearningRules.CheckResult("passed", null, null, -2m).Keys);
    }

    [Fact]
    public void FR_HRM_LND_02_the_budget_period_is_the_calendar_year_of_the_session()
    {
        var (from, to) = LearningRules.BudgetYear(new DateOnly(2027, 6, 15));
        Assert.Equal(new DateOnly(2027, 1, 1), from);
        Assert.Equal(new DateOnly(2027, 12, 31), to);
    }

    [Fact]
    public void FR_HRM_LND_02_the_hand_written_permissions_are_in_the_manifest_the_roles_and_both_languages_and_every_error_text_exists()
    {
        var root = RepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var codes = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(LearningPermissions.HandWritten, c => Assert.Contains(c, codes));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Learning/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "learning.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "learning.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(LearningPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var keys = Directory.EnumerateFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains("Learning", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.learning\\.[a-z_]+)\"").Select(m => m.Groups[1].Value))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(keys);
        Assert.All(keys, k => Assert.True(en.ContainsKey(k), k));

        // The baseline roles: the employee asks for a seat and reads the catalogue, HR schedules sessions, a manager nominates and records.
        var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json"))).RootElement.GetProperty("roles").EnumerateArray()
            .ToDictionary(r => r.GetProperty("code").GetString()!, r => r.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Contains(LearningPermissions.Request, roles["employee"]);
        Assert.Contains(LearningPermissions.Request, roles["line_manager"]);
        Assert.Contains(LearningPermissions.Manage, roles["hr_admin"]);
        Assert.DoesNotContain(LearningPermissions.Manage, roles["employee"]);
        Assert.DoesNotContain(LearningPermissions.Record, roles["employee"]);
    }

    [Fact]
    public void FR_HRM_LND_02_the_enrolment_route_goes_to_the_line_manager_and_adds_the_hr_step_only_when_over_budget()
    {
        var root = RepoRoot();
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        var type = doc.RootElement.GetProperty("document_types").EnumerateArray().Single(t => t.GetProperty("code").GetString() == LearningEvents.DocumentType);

        var steps = type.GetProperty("default_route").GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(["manager", "hr_budget"], steps.Select(s => s.GetProperty("key").GetString()));
        Assert.False(steps[0].TryGetProperty("condition", out _));
        Assert.Equal("over_budget", steps[1].GetProperty("condition").GetProperty("field").GetString());
    }

    [Fact]
    public void FR_HRM_LND_02_the_budget_setting_is_declared_with_no_number_filled_in()
    {
        var root = RepoRoot();
        var yaml = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Settings/settings.yaml"));
        var at = yaml.IndexOf("hrm.lnd.budget_per_unit", StringComparison.Ordinal);
        Assert.True(at > 0);
        Assert.Contains("default: 0", yaml.AsSpan(at, 120), StringComparison.Ordinal);
    }

    /// <summary>B164 (G34, R-3874): a participant speaks once the session is over, whether or not HR has recorded the results.</summary>
    [Theory]
    [InlineData("enrolled", "open", -1, true)]
    [InlineData("enrolled", "open", 1, false)]
    [InlineData("enrolled", "completed", 1, true)]
    [InlineData("enrolled", "cancelled", -1, false)]
    [InlineData("completed", "completed", -1, true)]
    [InlineData("failed", "completed", -1, true)]
    [InlineData("no_show", "completed", -1, false)]
    [InlineData("withdrawn", "completed", -1, false)]
    [InlineData("waitlisted", "open", -1, false)]
    public void G34_FR_HRM_LND_03_feedback_is_open_to_whoever_took_part_once_the_session_is_over(string seat, string session, int endsInHours, bool open)
    {
        var now = new DateTimeOffset(2032, 5, 4, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(open, LearningRules.FeedbackOpen(seat, session, now.AddHours(endsInHours), now));
    }

    [Fact]
    public void G34_FR_HRM_LND_03_feedback_needs_a_rating_of_one_to_five_and_a_text_of_limited_length()
    {
        Assert.Empty(LearningRules.CheckFeedback(1, null));
        Assert.Empty(LearningRules.CheckFeedback(5, new string('x', 2000)));
        Assert.Equal(["rating"], LearningRules.CheckFeedback(null, "good").Keys);
        Assert.Equal(["rating"], LearningRules.CheckFeedback(0, null).Keys);
        Assert.Equal(["comment"], LearningRules.CheckFeedback(3, new string('x', 2001)).Keys);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
