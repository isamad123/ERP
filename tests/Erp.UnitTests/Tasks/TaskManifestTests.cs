using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Contracts.Tasks;

namespace Erp.UnitTests.Tasks;

/// <summary>
/// Slice S1.67a Build item 10 (FR-HRM-TFA-24, ROL-03, OFF-01, R-993, R-1007): the task texts exist in English and Urdu for every key the code answers, the permissions are
/// declared and given to the baseline roles as ruled, the review route has the reviewer field and never lets a subject decide, and the phone commands are declared with
/// the review decisions, assignment, reassignment, cancel and reopen left out.
/// </summary>
public sealed partial class TaskManifestTests
{
    private static readonly string Root = TaskStateMachineTests.Root();

    [Fact]
    public void FR_HRM_TFA_62_every_task_text_is_in_english_and_urdu_and_every_permission_is_declared()
    {
        var folder = Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Contracts/Tasks/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "tasks.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "tasks.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        var sources = Directory.GetFiles(Path.Combine(Root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains("/Tasks/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal));
        var used = sources.SelectMany(f => Key().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.True(used.Count > 40);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
        var declared = File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.All(TaskPermissions.HandWritten, c =>
        {
            Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal);
            Assert.True(en.ContainsKey("permissions." + c), c);
        });
    }

    [Fact]
    public void FR_HRM_ROL_03_the_baseline_roles_get_the_task_permissions_as_ruled()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        HashSet<string> Of(string role) => [.. doc.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == role)
            .GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).Where(p => p.StartsWith("hrm.task", StringComparison.Ordinal) || p.StartsWith("hrm.field_duty", StringComparison.Ordinal))];
        Assert.Equal([TaskPermissions.Update], Of("employee"));
        var manager = Of("line_manager");
        Assert.Contains(TaskPermissions.Assign, manager);
        Assert.Contains(TaskPermissions.Review, manager);
        Assert.DoesNotContain(TaskPermissions.Reopen, manager); // only HR reopens (slice open point 4: no supervisor role)
        Assert.DoesNotContain(TaskPermissions.AssignCrossEntity, manager);
        Assert.Contains(TaskPermissions.FieldDutyManage, manager); // G25, ruled by the product owner (R-3418): for the direct team, never for themselves
        Assert.True(TaskPermissions.HandWritten.Where(p => p != TaskPermissions.Update && p != TaskPermissions.MapExecutive).All(Of("hr_admin").Contains));

        // S1.67b (R-1053, R-1054): the senior-management map permission is in no baseline role; event positions and the spreadsheet import are HR's alone; the line manager
        // reads the reports, the aggregated map and one person's analytics inside the direct team only.
        foreach (var role in doc.RootElement.GetProperty("roles").EnumerateArray())
        {
            // The map for senior management is in the role made for it and in no other (R-3476).
            Assert.Equal(role.GetProperty("code").GetString() == "map_viewer", role.GetProperty("permissions").EnumerateArray().Any(p => p.GetString() == TaskPermissions.MapExecutive));
        }

        Assert.Contains(TaskPermissions.ReportsRead, manager);
        Assert.Contains(TaskPermissions.AnalyticsIndividual, manager);
        Assert.Contains(TaskPermissions.Map, manager);
        Assert.DoesNotContain(TaskPermissions.ViewLocation, manager);
        Assert.DoesNotContain(TaskPermissions.Import, manager);
        Assert.DoesNotContain(TaskPermissions.ReportsRead, Of("employee"));
    }

    [Fact]
    public void FR_HRM_TFA_24_FR_XM_32_the_review_route_names_the_reviewer_and_keeps_the_subjects_out()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        var review = doc.RootElement.GetProperty("document_types").EnumerateArray().Single(d => d.GetProperty("code").GetString() == TaskNames.ReviewDocumentType);
        Assert.Equal("hrm.tasks", review.GetProperty("entitlement_key").GetString());
        Assert.Equal(["assignee"], review.GetProperty("subject_fields").EnumerateArray().Select(x => x.GetString()));
        var step = review.GetProperty("default_route").GetProperty("steps")[0];
        Assert.Equal("document_user", step.GetProperty("approver").GetProperty("kind").GetString());
        Assert.Equal("reviewer", step.GetProperty("approver").GetProperty("field").GetString());
        Assert.False(review.GetProperty("bulk_approval").GetBoolean());
    }

    [Fact]
    public void FR_HRM_OFF_01_the_task_commands_are_declared_and_decisions_are_never_offline()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/mobile-commands.json")));
        var commands = doc.RootElement.GetProperty("commands").EnumerateArray().Where(c => c.GetProperty("code").GetString()!.StartsWith("hrm.task.", StringComparison.Ordinal))
            .ToDictionary(c => c.GetProperty("code").GetString()!, c => c.GetProperty("offline").GetBoolean());
        Assert.Equal(
            [TaskNames.AcknowledgeCommand, TaskNames.CannotPerformCommand, TaskNames.CheckpointCommand, TaskNames.HoldCommand, TaskNames.ProgressCommand, TaskNames.ResumeCommand,
             TaskNames.ReworkCommand, TaskNames.StartCommand, TaskNames.SubmitCommand],
            commands.Keys.Order(StringComparer.Ordinal));
        Assert.False(commands[TaskNames.HoldCommand]);
        Assert.False(commands[TaskNames.ResumeCommand]);
        Assert.True(commands[TaskNames.SubmitCommand]);
        Assert.Contains(doc.RootElement.GetProperty("entities").EnumerateArray(), e => e.GetProperty("code").GetString() == TaskNames.SyncEntity && e.GetProperty("conflict").GetString() == "server_wins");
        var endpoints = File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Api/Tasks/TaskEndpoints.cs"));
        foreach (var never in new[] { "assign", "reassign", "cancel", "reopen", "approve", "reject" })
        {
            Assert.DoesNotContain("hrm.task." + never + "\"", File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/mobile-commands.json")), StringComparison.Ordinal);
        }

        Assert.Contains("TaskNames.SubmitCommand", endpoints, StringComparison.Ordinal);
    }

    [GeneratedRegex("\"(errors\\.hrm\\.(?:task|task_setup|field_duty)[a-z_.]*)\"")]
    private static partial Regex Key();
}
