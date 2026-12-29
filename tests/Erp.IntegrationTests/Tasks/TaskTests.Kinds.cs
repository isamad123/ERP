#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;

namespace Erp.IntegrationTests.Tasks;

/// <summary>What a task takes from its kind, giving out without a due date, and names beside numbers (slice G37; lines B188 to B190). The answers are those the pages are tested with (R-3441).</summary>
public sealed partial class TaskTests
{
    private static List<string> Steps(JsonElement task) => [.. task.GetProperty("checkpoints").EnumerateArray().Select(c => c.GetProperty("title").GetString()!)];

    [Trait("Requirement", "FR-HRM-TFA-07")]
    [Fact]
    public async Task FR_HRM_TFA_07_a_task_that_lacks_a_compulsory_step_of_its_kind_is_refused_by_name_and_a_write_without_steps_gets_it()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync(checkpoints: [new { title = "Meter photographed", required = true, evidenceKinds = new[] { "photo" } }], mode: "shared", reviewerRule: "assigner");
        var kinds = (await _h.GetAsync(r.ManagerUser, $"/api/hrm/task-types?companyId={r.Org.Company}", Ct)).Json;
        var kind = kinds.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == type);
        Web.WebAnswers.Same("task-kind", kind, "completionMode", "reviewerRule", "status");

        var without = await r.DraftAsync(type, extra: new { checkpoints = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, without.Status);
        Assert.Equal("errors.hrm.task.compulsory_step_missing", without.Json.GetProperty("errors").GetProperty("checkpoints")[0].GetString());
        Assert.Equal("Meter photographed", without.Json.GetProperty("missingSteps")[0].GetString());
        Web.WebAnswers.Same("task-step-missing", without.Json);

        var optional = await r.DraftAsync(type, extra: new { checkpoints = new[] { new { title = "meter photographed ", required = false } } });
        Assert.Equal(HttpStatusCode.BadRequest, optional.Status);

        var own = await r.DraftAsync(type, extra: new { checkpoints = new[] { new { title = " METER photographed", required = true }, new { title = "Seal checked", required = false } } });
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);
        var changed = await _h.PutAsync(r.ManagerUser, $"{TaskRig.Tasks}/{own.Json.GetProperty("id").GetGuid()}",
            new { rowVersion = own.Json.GetProperty("rowVersion").GetInt64(), typeCode = type, title = "Inspect", checkpoints = Array.Empty<object>() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, changed.Status);

        // A write that names no steps (import, repeating rule, template) is not refused: the compulsory ones are there.
        var silent = await r.DraftAsync(type);
        Assert.True(silent.Status == HttpStatusCode.Created, silent.Body);
        Assert.Equal(["Meter photographed"], Steps((await r.GetAsync(r.ManagerUser, silent.Json.GetProperty("id").GetGuid())).Json));

        var template = TaskRig.Code("p");
        var made = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-templates",
            new { companyId = r.Org.Company, code = template, name = new { en = "Round " + template }, typeCode = type, title = "Evening round", checkpoints = new[] { new { title = "Gate closed", required = true } } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var fromTemplate = await r.DraftAsync(type, extra: new { templateCode = template });
        Assert.True(fromTemplate.Status == HttpStatusCode.Created, fromTemplate.Body);
        Assert.Equal(["Gate closed", "Meter photographed"], Steps((await r.GetAsync(r.ManagerUser, fromTemplate.Json.GetProperty("id").GetGuid())).Json));
    }

    [Trait("Requirement", "FR-HRM-TFA-03")]
    [Fact]
    public async Task FR_HRM_TFA_03_giving_out_a_task_without_a_due_date_is_refused_on_the_due_date()
    {
        var r = await TaskRig.CreateAsync(_h);
        var draft = await r.DraftAsync(await r.TypeAsync(), extra: new { dueAt = (DateTimeOffset?)null });
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var refused = await r.AssignAsync(draft.Json.GetProperty("id").GetGuid(), [r.Employee]);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("errors.hrm.task.due_required", refused.Json.GetProperty("errors").GetProperty("dueAt")[0].GetString());
        Web.WebAnswers.Same("task-due-required", refused.Json);
    }

    [Trait("Requirement", "FR-HRM-TFA-17")]
    [Trait("Requirement", "FR-HRM-TFA-53")]
    [Fact]
    public async Task FR_HRM_TFA_17_names_stand_beside_the_numbers_only_for_a_reader_who_may_see_them()
    {
        var r = await TaskRig.CreateAsync(_h);
        var id = await r.AssignedAsync(await r.TypeAsync(mode: "shared"), r.Employee, r.Colleague);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, id, "acknowledge")).Status);

        static string? Name(JsonElement person) => person.GetProperty("name").GetString();
        JsonElement Of(JsonElement task, Guid employment) => task.GetProperty("assignees").EnumerateArray().Single(a => a.GetProperty("employmentId").GetGuid() == employment);

        // The manager reads the direct team: names everywhere, and the person who acted is named in the history.
        var seen = (await r.GetAsync(r.ManagerUser, id)).Json;
        Assert.NotNull(Name(Of(seen, r.Employee)));
        Assert.NotNull(Name(Of(seen, r.Colleague)));
        var history = (await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}/{id}/history", Ct)).Json;
        var acknowledged = history.GetProperty("items").EnumerateArray().Single(h => h.GetProperty("actorUserId").GetGuid() == r.EmployeeUser);
        Assert.Equal(Name(Of(seen, r.Employee)), Name(acknowledged.GetProperty("actor")));
        Web.WebAnswers.Same("task-names", JsonSerializer.SerializeToElement(new { task = seen, history }, JsonSerializerOptions.Web), "status", "toStatus", "fromStatus", "kind");
        var listed = (await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}?search={seen.GetProperty("taskNo").GetString()}", Ct)).Json.GetProperty("items")[0];
        Assert.NotNull(Name(Of(listed, r.Colleague)));
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.persons' and actor_user_id = $1 and 'first_name' = any(fields)", r.ManagerUser) > 0);

        // An assignee has no right to the colleague's record: the colleague's number alone, their own name shown.
        var own = (await r.GetAsync(r.EmployeeUser, id)).Json;
        Assert.NotNull(Name(Of(own, r.Employee)));
        Assert.Null(Name(Of(own, r.Colleague)));
        Assert.NotEmpty(Of(own, r.Colleague).GetProperty("employeeNo").GetString()!);
        var theirs = (await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{id}/history", Ct)).Json.GetProperty("items").EnumerateArray()
            .Single(h => h.GetProperty("actorUserId").GetGuid() == r.EmployeeUser).GetProperty("actor");
        Assert.Null(Name(theirs));
        Assert.NotEmpty(theirs.GetProperty("employeeNo").GetString()!);
    }
}
