using System.Text.Json;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;

namespace Erp.UnitTests.Performance;

/// <summary>Slice S1.49a (performance): phases and deadlines, the cycle's order, weights, targets and the progress computed in decimal; permissions, texts, roles and the approval route.</summary>
public sealed class PerformanceUnitTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private const string AllPhases = """{"goal_setting":"2027-01-31","self_review":"2027-12-10","manager_review":"2027-12-20","calibration_input":"2027-12-24","sign_off":"2027-12-31"}""";

    [Fact]
    public void FR_HRM_PRF_01_phases_need_all_five_deadlines_in_order_and_none_before_the_period_starts()
    {
        var start = new DateOnly(2027, 1, 1);
        var (ok, error) = PerformanceRules.ParsePhases(Json(AllPhases), start);
        Assert.Null(error);
        Assert.Equal(new DateOnly(2027, 12, 31), ok!["sign_off"]);

        Assert.Equal(PerformanceRules.PhasesInvalid, PerformanceRules.ParsePhases(Json("""{"goal_setting":"2027-01-31"}"""), start).Error);
        Assert.Equal(PerformanceRules.PhasesInvalid, PerformanceRules.ParsePhases(null, start).Error);
        Assert.Equal(PerformanceRules.PhasesInvalid, PerformanceRules.ParsePhases(Json(AllPhases.Replace("2027-12-10", "10/12/2027", StringComparison.Ordinal)), start).Error);
        Assert.Equal(PerformanceRules.PhasesOutOfOrder, PerformanceRules.ParsePhases(Json(AllPhases.Replace("2027-12-10", "2027-01-15", StringComparison.Ordinal)), start).Error);
        Assert.Equal(PerformanceRules.PhasesOutOfOrder, PerformanceRules.ParsePhases(Json(AllPhases), new DateOnly(2028, 1, 1)).Error);
    }

    [Fact]
    public void FR_HRM_PRF_01_a_deadline_that_has_passed_is_due_once_and_only_while_the_cycle_is_open()
    {
        var phases = PerformanceRules.ParsePhases(Json(AllPhases), new DateOnly(2027, 1, 1)).Phases!;
        var day = new DateOnly(2027, 12, 11);
        Assert.Equal(["goal_setting", "self_review"], PerformanceRules.PhasesDue("in_progress", phases, day, new HashSet<string>()));
        Assert.Equal(["self_review"], PerformanceRules.PhasesDue("in_progress", phases, day, new HashSet<string> { "goal_setting" }));
        Assert.Empty(PerformanceRules.PhasesDue("in_progress", phases, day, new HashSet<string> { "goal_setting", "self_review" }));
        Assert.Empty(PerformanceRules.PhasesDue("closed", phases, day, new HashSet<string>()));
        Assert.Empty(PerformanceRules.PhasesDue("draft", phases, day, new HashSet<string>()));
        Assert.Empty(PerformanceRules.PhasesDue("goal_setting", phases, new DateOnly(2027, 1, 30), new HashSet<string>()));
        Assert.True(PerformanceRules.ForEmployee("self_review"));
        Assert.False(PerformanceRules.ForEmployee("sign_off"));
    }

    [Fact]
    public void FR_HRM_PRF_01_a_cycle_moves_through_goal_setting_progress_and_review_and_closes_from_any_open_state()
    {
        Assert.Equal("in_progress", PerformanceRules.NextStatus("goal_setting"));
        Assert.Equal("reviewing", PerformanceRules.NextStatus("in_progress"));
        Assert.Null(PerformanceRules.NextStatus("reviewing"));
        Assert.Null(PerformanceRules.NextStatus("draft"));
        Assert.Null(PerformanceRules.NextStatus("closed"));
        Assert.True(PerformanceRules.IsOpen("goal_setting"));
        Assert.True(PerformanceRules.IsOpen("in_progress"));
        Assert.True(PerformanceRules.IsOpen("reviewing"));
        Assert.False(PerformanceRules.IsOpen("draft"));
        Assert.False(PerformanceRules.IsOpen("closed"));
        Assert.Null(PerformanceRules.CheckReviewTypes(["self", "manager", "peer"]));
        Assert.NotNull(PerformanceRules.CheckReviewTypes([]));
        Assert.NotNull(PerformanceRules.CheckReviewTypes(["self", "self"]));
        Assert.NotNull(PerformanceRules.CheckReviewTypes(["boss"]));
    }

    [Fact]
    public void FR_HRM_PRF_02_the_weights_of_sub_goals_must_add_up_exactly_to_the_weight_of_the_goal_above()
    {
        Assert.True(PerformanceRules.WeightsAddUp(0.5m, [0.2m, 0.3m]));
        Assert.True(PerformanceRules.WeightsAddUp(0.3m, [0.1m, 0.2m])); // exact in decimal, not 0.30000000000000004
        Assert.False(PerformanceRules.WeightsAddUp(0.5m, [0.2m, 0.2m]));
        Assert.False(PerformanceRules.WeightsAddUp(0.5m, [0.3m, 0.3m]));
        Assert.Null(PerformanceRules.CheckWeight(1m));
        Assert.Null(PerformanceRules.CheckWeight(0.000001m));
        Assert.NotNull(PerformanceRules.CheckWeight(0m));
        Assert.NotNull(PerformanceRules.CheckWeight(1.01m));
        Assert.NotNull(PerformanceRules.CheckWeight(null));
    }

    [Fact]
    public void FR_HRM_PRF_02_a_target_names_a_direction_a_number_and_for_lower_is_better_a_starting_figure()
    {
        var (higher, e1) = PerformanceRules.ParseTarget(Json("""{"value": 200, "unit": "units", "direction": "higher"}"""));
        Assert.Null(e1);
        Assert.Equal(200m, higher!.Value);
        Assert.Equal("higher", higher.Direction);

        Assert.Equal(PerformanceRules.BaselineRequired, PerformanceRules.ParseTarget(Json("""{"value": 5, "direction": "lower"}""")).Error);
        Assert.Null(PerformanceRules.ParseTarget(Json("""{"value": 5, "start": 20, "direction": "lower"}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(Json("""{"value": 25, "start": 20, "direction": "lower"}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(Json("""{"value": 0, "direction": "higher"}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(Json("""{"direction": "higher"}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(Json("""{"value": 1, "direction": "sideways"}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(Json("""{"value": 1, "direction": "higher", "extra": true}""")).Error);
        Assert.Equal(PerformanceRules.TargetInvalid, PerformanceRules.ParseTarget(null).Error);
        var (none, e2) = PerformanceRules.ParseTarget(Json("""{"direction": "none", "unit": "milestone"}"""));
        Assert.Null(e2);
        Assert.Null(PerformanceRules.Compute(none!, 5m));
    }

    [Theory]
    [InlineData(50, 0.25)]
    [InlineData(200, 1)]
    [InlineData(250, 1)] // overachievement is kept at the whole
    [InlineData(-5, 0)]
    [InlineData(1, 0.005)]
    public void FR_HRM_PRF_02_progress_is_computed_in_decimal_from_the_target_for_higher_is_better(int actual, double expected)
    {
        var target = new GoalTarget("higher", 200m, null, null);
        Assert.Equal((decimal)expected, PerformanceRules.Compute(target, actual));
    }

    [Fact]
    public void FR_HRM_PRF_02_progress_for_lower_is_better_runs_from_the_starting_figure_to_the_target_and_is_exact_in_decimal()
    {
        var target = new GoalTarget("lower", 5m, 25m, null);
        Assert.Equal(0m, PerformanceRules.Compute(target, 25m));
        Assert.Equal(0.5m, PerformanceRules.Compute(target, 15m));
        Assert.Equal(1m, PerformanceRules.Compute(target, 5m));
        Assert.Equal(1m, PerformanceRules.Compute(target, 1m));
        // One third: six decimals, rounded away from zero, no floating point.
        Assert.Equal(0.333333m, PerformanceRules.Compute(new GoalTarget("higher", 3m, null, null), 1m));
        Assert.Equal(0.666667m, PerformanceRules.Compute(new GoalTarget("higher", 3m, null, null), 2m));
        Assert.Equal(0.1m, PerformanceRules.Compute(new GoalTarget("higher", 1000m, 100m, null), 190m)); // from a starting figure of 100
        Assert.Null(PerformanceRules.CheckManualProgress(0.4m));
        Assert.NotNull(PerformanceRules.CheckManualProgress(1.2m));
        Assert.NotNull(PerformanceRules.CheckManualProgress(null));
    }

    [Fact]
    public void FR_HRM_PRF_02_a_number_may_arrive_as_text_and_goal_text_is_checked()
    {
        Assert.True(PerformanceRules.TryNumber(Json("\"12.5\""), out var v));
        Assert.Equal(12.5m, v);
        Assert.False(PerformanceRules.TryNumber(Json("\"abc\""), out _));
        Assert.False(PerformanceRules.TryNumber(Json("true"), out _));
        Assert.Equal(PerformanceRules.Required, PerformanceRules.CheckGoalText(" ", null, null));
        Assert.Equal(PerformanceRules.TextTooLong, PerformanceRules.CheckGoalText(new string('x', 301), null, null));
        Assert.Null(PerformanceRules.CheckGoalText("Raise sales", "description", "Customer"));
    }

    [Fact]
    public void FR_HRM_PRF_01_the_hand_written_permissions_are_in_the_manifest_the_roles_and_both_languages_and_every_error_text_exists()
    {
        var root = RepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var codes = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(PerformancePermissions.HandWritten, c => Assert.Contains(c, codes));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Performance/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "performance.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "performance.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(PerformancePermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var keys = Directory.EnumerateFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains("Performance", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.performance\\.[a-z_]+)\"").Select(m => m.Groups[1].Value))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(keys);
        Assert.All(keys, k => Assert.True(en.ContainsKey(k), k));

        // GHR-09, FR-XM-32: HR makes cycles; the employee and the line manager manage goals inside their data scope and cannot make cycles.
        var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json"))).RootElement.GetProperty("roles").EnumerateArray()
            .ToDictionary(r => r.GetProperty("code").GetString()!, r => r.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Contains(PerformancePermissions.ManageGoals, roles["employee"]);
        Assert.Contains(PerformancePermissions.RecordProgress, roles["employee"]);
        Assert.Contains(PerformancePermissions.ManageGoals, roles["line_manager"]);
        Assert.Contains(PerformancePermissions.ManageCycles, roles["hr_admin"]);
        Assert.Contains(PerformancePermissions.ManageParticipants, roles["hr_admin"]);
        Assert.DoesNotContain(PerformancePermissions.ManageCycles, roles["employee"]);
        Assert.DoesNotContain(PerformancePermissions.ManageCycles, roles["line_manager"]);
        Assert.DoesNotContain(PerformancePermissions.ManageParticipants, roles["employee"]);
    }

    [Fact]
    public void FR_HRM_PRF_02_the_goal_route_goes_to_the_line_manager_of_the_owner_with_hr_as_fallback()
    {
        var root = RepoRoot();
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        var type = doc.RootElement.GetProperty("document_types").EnumerateArray().Single(t => t.GetProperty("code").GetString() == PerformanceEvents.GoalDocumentType);
        var steps = type.GetProperty("default_route").GetProperty("steps").EnumerateArray().ToList();
        Assert.Single(steps);
        Assert.Equal("manager", steps[0].GetProperty("approver").GetProperty("kind").GetString());
        Assert.Equal("hr_admin", steps[0].GetProperty("fallback").GetProperty("role").GetString());
        Assert.Equal("employment", type.GetProperty("subject_employment_field").GetString());
    }

    [Fact]
    public void FR_HRM_PRF_01_the_phase_reminder_event_and_job_are_declared()
    {
        var root = RepoRoot();
        var events = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/notification-events.json")));
        Assert.Contains(events.RootElement.GetProperty("events").EnumerateArray(), e => e.GetProperty("code").GetString() == PerformanceEvents.PhaseDue);
        var jobs = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/jobs.json")));
        Assert.Contains(jobs.RootElement.GetProperty("jobs").EnumerateArray(), j => j.GetProperty("code").GetString() == PerformanceEvents.PhaseJob);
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
