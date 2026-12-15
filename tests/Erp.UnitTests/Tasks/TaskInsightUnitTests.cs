#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;

namespace Erp.UnitTests.Tasks;

/// <summary>The reminder rules, the report measures and the visibility table of field tasks part b (slice S1.67b; FR-HRM-TFA-18, -50, -56, -61, -68; R-1051, R-1052, R-1055).</summary>
public sealed partial class TaskInsightUnitTests
{
    private static readonly DateTimeOffset Given = new(2027, 1, 10, 6, 0, 0, TimeSpan.Zero);
    private static readonly TaskReminderSettings Settings = new(AckReminderHours: 2, AckEscalationHours: 6, DeadlineReminderHours: 12);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public void FR_HRM_TFA_18_an_unacknowledged_task_reminds_after_the_first_setting_and_escalates_after_the_second_once_each()
    {
        var facts = new TaskReminderFacts(TaskStatuses.Assigned, Given, Given.AddDays(5));
        Assert.Empty(TaskReminderRules.Due(facts, Settings, Given.AddHours(1), []));
        Assert.Equal([TaskReminderKinds.AckReminder], TaskReminderRules.Due(facts, Settings, Given.AddHours(2), []));
        Assert.Equal([TaskReminderKinds.AckEscalation], TaskReminderRules.Due(facts, Settings, Given.AddHours(7), [TaskReminderKinds.AckReminder]));
        Assert.Equal([TaskReminderKinds.AckReminder, TaskReminderKinds.AckEscalation], TaskReminderRules.Due(facts, Settings, Given.AddHours(7), [])); // a late run raises what is still owed
        Assert.Empty(TaskReminderRules.Due(facts, Settings, Given.AddHours(70), [TaskReminderKinds.AckReminder, TaskReminderKinds.AckEscalation]));
    }

    [Fact]
    public void FR_HRM_TFA_18_a_setting_at_zero_sends_no_reminder_and_an_acknowledged_task_sends_no_acknowledgement_reminder()
    {
        var off = new TaskReminderSettings(0, 0, 0);
        var assigned = new TaskReminderFacts(TaskStatuses.Assigned, Given, Given.AddDays(5));
        Assert.Empty(TaskReminderRules.Due(assigned, off, Given.AddDays(3), []));
        var acknowledged = assigned with { Status = TaskStatuses.Acknowledged };
        Assert.Empty(TaskReminderRules.Due(acknowledged, Settings, Given.AddHours(20), []));
    }

    [Fact]
    public void FR_HRM_TFA_50_a_task_reminds_before_it_is_due_and_reports_overdue_to_the_assignee_and_the_supervisor_once()
    {
        var facts = new TaskReminderFacts(TaskStatuses.InProgress, Given, Given.AddHours(48));
        Assert.Empty(TaskReminderRules.Due(facts, Settings, Given.AddHours(35), []));
        Assert.Equal([TaskReminderKinds.DeadlineReminder], TaskReminderRules.Due(facts, Settings, Given.AddHours(36), []));
        Assert.Equal([TaskReminderKinds.Overdue, TaskReminderKinds.OverdueEscalation], TaskReminderRules.Due(facts, Settings, Given.AddHours(49), [TaskReminderKinds.DeadlineReminder]));
        Assert.Empty(TaskReminderRules.Due(facts, Settings, Given.AddHours(90), [TaskReminderKinds.Overdue, TaskReminderKinds.OverdueEscalation]));
        Assert.Equal([TaskReminderKinds.Overdue, TaskReminderKinds.OverdueEscalation], TaskReminderRules.Due(facts, new TaskReminderSettings(0, 0, 0), Given.AddHours(49), [])); // the overdue notice needs no setting
    }

    [Theory]
    [InlineData(TaskStatuses.Draft)]
    [InlineData(TaskStatuses.OnHold)]
    [InlineData(TaskStatuses.Submitted)]
    [InlineData(TaskStatuses.Completed)]
    [InlineData(TaskStatuses.Rejected)]
    [InlineData(TaskStatuses.Closed)]
    public void FR_HRM_TFA_61_a_task_that_waits_for_somebody_else_or_is_decided_raises_nothing(string status) =>
        Assert.Empty(TaskReminderRules.Due(new TaskReminderFacts(status, Given, Given.AddHours(1)), Settings, Given.AddDays(9), []));

    [Fact]
    public void FR_HRM_TFA_18_only_the_assignee_facing_kinds_wait_for_a_working_day()
    {
        Assert.Equal([TaskReminderKinds.AckReminder, TaskReminderKinds.DeadlineReminder, TaskReminderKinds.Overdue], TaskReminderKinds.All.Where(TaskReminderKinds.ForAssignee));
        Assert.DoesNotContain(TaskReminderKinds.AckEscalation, TaskReminderKinds.All.Where(TaskReminderKinds.ForAssignee));
        Assert.DoesNotContain(TaskReminderKinds.OverdueEscalation, TaskReminderKinds.All.Where(TaskReminderKinds.ForAssignee));
    }

    [Fact]
    public void FR_HRM_TFA_56_rates_are_exact_decimals_and_turnaround_is_a_time_between_two_recorded_moments()
    {
        Assert.Equal(0.6667m, TaskMeasures.Rate(2, 3));
        Assert.Equal(0.125m, TaskMeasures.Rate(1, 8));
        Assert.Null(TaskMeasures.Rate(0, 0));
        Assert.Equal(90, TaskMeasures.Minutes(Given, Given.AddMinutes(90.9)));
        Assert.Null(TaskMeasures.Minutes(Given, Given.AddMinutes(-1)));
        Assert.Null(TaskMeasures.Minutes(null, Given));
        Assert.Equal(15.0m, TaskMeasures.Average([10, 20]));
        Assert.Equal(13.3m, TaskMeasures.Average([10, 10, 20]));
        Assert.Null(TaskMeasures.Average([]));
    }

    [Fact]
    public void FR_HRM_TFA_56_no_measure_counts_events_positions_or_presence_and_each_has_a_definition_in_both_languages()
    {
        var banned = new[] { "event", "gps", "position", "presence", "location", "distance", "visit" };
        Assert.All(TaskMeasures.All, m => Assert.DoesNotContain(banned, b => m.Code.Contains(b, StringComparison.Ordinal)));
        var folder = Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Contracts/Tasks/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "tasks.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "tasks.ur.json")))!;
        Assert.All(TaskMeasures.All, m => Assert.True(en.ContainsKey(m.DefinitionKey) && ur.ContainsKey(m.DefinitionKey), m.DefinitionKey));
        Assert.All(TaskVisibilityRules.Items, i => Assert.True(en.ContainsKey(i.LabelKey) && ur.ContainsKey(i.LabelKey), i.LabelKey));
        Assert.All(TaskVisibilityRules.NeverShown, k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k), k));
    }

    [Fact]
    public void FR_HRM_TFA_56_the_report_views_and_row_classes_have_no_position_text_or_answer_column_and_read_hr_tables_only()
    {
        var rules = File.ReadAllText(Path.Combine(Root(), "tools/Erp.CodeGen/rules.yaml"));
        var views = ViewName().Matches(rules).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["hrm.rpt_tfa_activity", "hrm.rpt_tfa_events", "hrm.rpt_tfa_submissions", "hrm.rpt_tfa_tasks"], views.Order(StringComparer.Ordinal));
        var forbidden = new[] { "position", "latitude", "longitude", "comment", "reason", "answers", "summary", "details", "recipient", "signature", "file_id", "accuracy", "distance", "instructions", "description", "salary", "pay_" };
        foreach (var view in views)
        {
            var start = rules.IndexOf("create or replace view " + view, StringComparison.Ordinal);
            var text = rules[start..rules.IndexOf("grant select on " + view, start, StringComparison.Ordinal)];
            Assert.All(forbidden, word => Assert.DoesNotContain(word, text.Replace("closure_reason", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)); // closure_reason is a code of three values, not a person's words
            Assert.All(new[] { " org.", " iam.", " ntf.", " doc.", " wf.", " cfg.", " itg.", " ref." }, f => Assert.DoesNotContain(f, text, StringComparison.Ordinal)); // no join to another module's schema (D-10)
        }

        // The row classes mirror them: none has a member of those names either.
        var rows = typeof(TaskInsightUnitTests).Assembly.GetReferencedAssemblies().Where(a => a.Name == "Erp.Hrm.Infrastructure").Select(Assembly.Load).Single()
            .GetTypes().Where(t => t.Namespace == "Erp.Hrm.Infrastructure.Tasks.Reports" && t.Name.EndsWith("Row", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, rows.Count);
        Assert.All(rows.SelectMany(t => t.GetProperties()).Where(p => p.Name != "ClosureReason"), p => Assert.DoesNotContain(forbidden, f => p.Name.Contains(f.Replace("_", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void FR_HRM_TFA_68_every_visibility_item_names_a_declared_permission_and_a_party_the_page_can_show()
    {
        var declared = File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        var known = new[] { TaskVisibilityRules.Assigner, TaskVisibilityRules.Reviewer, TaskVisibilityRules.LineManager, TaskVisibilityRules.Holders };
        Assert.Equal(TaskVisibilityRules.Items.Count, TaskVisibilityRules.Items.Select(i => i.Code).Distinct().Count());
        foreach (var item in TaskVisibilityRules.Items)
        {
            Assert.Contains("\"" + item.Gate + "\"", declared, StringComparison.Ordinal);
            Assert.All(item.Parties, p => Assert.Contains(p, known));
            Assert.NotEmpty(item.Parties);
        }

        Assert.DoesNotContain(TaskVisibilityRules.Assigner, TaskVisibilityRules.Items.Single(i => i.Code == "evidence").Parties); // the assigner sees evidence only as a reviewer or a holder (R-992)
        Assert.Equal(TaskPermissions.ViewLocation, TaskVisibilityRules.Items.Single(i => i.Code == "event_positions").Gate);
    }

    [Fact]
    public void FR_HRM_TFA_57_the_report_codes_and_groupings_are_the_seven_reports_of_the_specification()
    {
        Assert.Equal(7, TaskReportCodes.All.Count);
        Assert.Equal(TaskReportCodes.All.Count, TaskReportCodes.All.Distinct().Count());
        Assert.Contains("employee", TaskReportCodes.GroupsOf(TaskReportCodes.AssignmentCompletion));
        Assert.DoesNotContain("employee", TaskReportCodes.GroupsOf(TaskReportCodes.FieldActivityArea)); // location results are never grouped by employee (TFA-56)
        Assert.DoesNotContain("employee", TaskReportCodes.GroupsOf(TaskReportCodes.DepartmentPerformance));
        Assert.Empty(TaskReportCodes.GroupsOf("nothing"));
    }

    [GeneratedRegex(@"create or replace view (hrm\.rpt_tfa_\w+)", RegexOptions.None, 5000)]
    private static partial Regex ViewName();
}
