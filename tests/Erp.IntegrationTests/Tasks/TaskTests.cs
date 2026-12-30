#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.Documents;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// Field tasks through the real API, access engine, workflow engine and PostgreSQL (slice S1.67a Build items 1 to 7 and 10; FR-HRM-TFA-01 to -36, -46, -48, -53, -62, -64, -66, -69;
/// FR-XM-05, -32; OFF-03, -06, -07). The spec's acceptance (a site visit with two photographs assigned to two people, each acknowledging, starting, uploading and
/// submitting; one approved and one returned with a comment), the status model at the API, scope, the reviewer never being a subject, evidence with its metadata
/// removed, and the phone's queued actions with replays and conflicts.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class TaskTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "tsk");
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await fx.SetClaimAsync(_h.Code, "addons", new JsonArray("mobile.apps"), Ct); // the phone's commands (S1.61a)
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    [Trait("Requirement", "FR-HRM-TFA-11")]
    [Trait("Requirement", "FR-HRM-TFA-24")]
    [Trait("Requirement", "FR-HRM-TFA-48")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_TFA_48_the_acceptance_two_people_each_submit_with_photographs_one_is_approved_and_one_returned_with_a_comment()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync(evidence: new { photos = 2 }, checkpoints: [new { title = "Meter photographed", required = true, evidenceKinds = new[] { "photo" } }]);
        var draft = await r.DraftAsync(type);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        Assert.Equal("draft", draft.Text("status"));
        Assert.StartsWith("TSK-", draft.Text("taskNo"), StringComparison.Ordinal);
        var group = draft.Json.GetProperty("id").GetGuid();

        // Two people in "each" mode: a group with one instance per person, each with the checkpoint and its own number.
        var assigned = await r.AssignAsync(group, [r.Employee, r.Colleague]);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        Assert.True(assigned.Json.GetProperty("isGroup").GetBoolean());
        var instances = assigned.Json.GetProperty("instances").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(2, instances.Count);
        var mine = await _h.ScalarAsync<Guid>("select t.id from hrm.tasks t join hrm.task_assignees a on a.task_id = t.id where t.parent_task_id = $1 and a.employment_id = $2", Ct, group, r.Employee);
        var theirs = instances.Single(i => i != mine);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_checkpoints where task_id = $1", mine));
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ActAsync(r.EmployeeUser, group, "acknowledge")).Status); // the group is worked through its instances

        foreach (var (task, user) in new[] { (mine, r.EmployeeUser), (theirs, r.ColleagueUser) })
        {
            await r.StartedAsync(user, task);
            var checkpoint = (await r.GetAsync(user, task)).Json.GetProperty("checkpoints")[0].GetProperty("id").GetGuid();
            var early = await r.ActAsync(user, task, "submit", new { summary = "Done" });
            Assert.Equal(HttpStatusCode.BadRequest, early.Status); // TFA-19: refused until the checkpoint and both photographs are there
            Assert.Contains("checkpoints", early.Body, StringComparison.Ordinal);
            Assert.Contains("photos", early.Body, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Created, (await r.ActAsync(user, task, $"checkpoints/{checkpoint}/complete", new { note = "Read 1234" })).Status);
            var files = new List<Guid>();
            foreach (var n in new[] { 1, 2 })
            {
                var up = await r.UploadAsync(user, task, TaskRig.Photo(), $"meter{n}.jpg", "image/jpeg", "task_photo");
                Assert.True(up.Status == HttpStatusCode.Created, up.Body);
                files.Add(up.Id!.Value);
            }

            var submitted = await r.ActAsync(user, task, "submit", new { summary = "Meter read", workMinutes = 35, fileIds = files });
            Assert.True(submitted.Status == HttpStatusCode.OK, submitted.Body);
            Assert.Equal("submitted", submitted.Text("status"));
        }

        // FR-XM-32 (review S1.67a M5, coordinator's ruling): the assignee never decides their own work; the line manager, who made and assigned the task but did
        // not do it, reviews it.
        var (review, holder) = await r.ReviewTaskAsync(mine);
        Assert.Equal(r.ManagerUser, holder);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.EmployeeUser, $"/api/wf/tasks/{review}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Approver, $"/api/wf/tasks/{review}/approve", new { comment = "not mine to decide" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "Fine" }, Ct)).Status);
        Assert.Equal("completed", await r.StatusAsync(mine));

        var (other, _) = await r.ReviewTaskAsync(theirs);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{other}/return", new { comment = "The second photograph is blurred" }, Ct)).Status);
        Assert.Equal("returned", await r.StatusAsync(theirs));
        Assert.Equal(1, await _h.ScalarAsync<int>("select rework_count from hrm.tasks where id = $1", Ct, theirs));

        // The returned person reworks and resubmits: the same review goes round again, and is approved.
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ColleagueUser, theirs, "rework")).Status);
        var again = await r.ActAsync(r.ColleagueUser, theirs, "submit", new { summary = "Sharper photograph" });
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        var (second, _) = await r.ReviewTaskAsync(theirs);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{second}/approve", new { comment = "Good" }, Ct)).Status);
        Assert.Equal("completed", await r.StatusAsync(theirs));
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.task_submissions where task_id = $1", theirs));
        Assert.Equal("returned|approved", await _h.ScalarAsync<string>("select string_agg(status, '|' order by revision_no) from hrm.task_submissions where task_id = $1", Ct, theirs));

        // TFA-17: the history holds every move with its actor, the comment of the return, and the status machine's path.
        var history = await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{theirs}/history", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        var moves = history.Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "status")
            .Select(i => i.GetProperty("toStatus").GetString()).ToList();
        Assert.Equal(["assigned", "acknowledged", "in_progress", "submitted", "returned", "in_progress", "submitted", "completed"], moves);
        Assert.Contains("The second photograph is blurred", history.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-TFA-14")]
    [Trait("Requirement", "FR-HRM-TFA-24")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_TFA_24_FR_XM_32_the_line_manager_who_assigned_reviews_and_a_returned_task_given_to_another_person_goes_to_review_again()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();

        // Review S1.67a M5 (coordinator's ruling): HR made the task, the line manager (who also holds the HR administrator's role, so sees HR's draft) assigned
        // it. Only the assignee is a subject, so the employee's line manager has the review as a person, not through the HR queue.
        await _h.AssignAsync(r.ManagerUser, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var draft = await r.DraftAsync(type, user: r.Org.Hr);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var task = draft.Json.GetProperty("id").GetGuid();
        var assigned = await r.AssignAsync(task, [r.Employee]);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        await r.StartedAsync(r.EmployeeUser, task);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done" })).Status);
        var (review, holder) = await r.ReviewTaskAsync(task);
        Assert.Equal(r.ManagerUser, holder);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"/api/wf/tasks/{review}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/return", new { comment = "Wrong meter" }, Ct)).Status);
        Assert.Equal("returned", await r.StatusAsync(task));

        // Review S1.67a M1 (TFA-14): the returned task is given to a colleague, who reworks and submits. The returned review is closed and a new one opened with
        // the colleague as requester and today's subjects; the person taken off is no longer a subject.
        var moved = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/reassign", new { fromEmploymentId = r.Employee, toEmploymentId = r.Colleague, reason = "Employee on leave" }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ColleagueUser, task, "rework")).Status);
        var again = await r.ActAsync(r.ColleagueUser, task, "submit", new { summary = "Right meter" });
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal("cancelled|running", await _h.ScalarAsync<string>(
            "select string_agg(status, '|' order by started_at) from wf.workflow_instances where document_type = 'hrm.task_review' and document_id = $1", Ct, task));
        Assert.Equal(r.ColleagueUser, await _h.ScalarAsync<Guid>(
            "select requester_user_id from wf.workflow_instances where document_type = 'hrm.task_review' and document_id = $1 and status = 'running'", Ct, task));
        var (second, secondHolder) = await r.ReviewTaskAsync(task);
        Assert.Equal(r.ManagerUser, secondHolder);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{second}/approve", new { comment = "Good" }, Ct)).Status);
        Assert.Equal("completed", await r.StatusAsync(task));
    }

    [Trait("Requirement", "FR-HRM-TFA-14")]
    [Trait("Requirement", "FR-ADM-USR-03")]
    [Fact]
    public async Task FR_HRM_TFA_14_S199_a_cancelled_review_tells_the_person_to_hand_the_work_in_again_and_a_returned_one_that_was_cancelled_can_be_handed_in_anew()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var task = await r.AssignedAsync(type, r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        async Task<Guid> HandInAsync()
        {
            var sent = await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done" });
            Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
            return await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.tasks where id = $1", Ct, task);
        }

        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var first = await HandInAsync();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/wf/instances/{first}/cancel", new { reason = "The reviewer has left" }, Ct)).Status);
        Assert.Equal("submitted", await r.StatusAsync(task));
        await using (var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
            for (var pass = 0; pass < 60 && await CountAsync("select count(*) from wf.outbox_messages where aggregate_id = $1 and published_at is null", first) > 0; pass++)
            {
                await dispatcher.DispatchOnceAsync(_h.Code, Ct);
            }
        }

        Assert.Equal($"hrm.task_review.cancelled /tasks/{task}", await _h.ScalarAsync<string>(
            "select string_agg(event_code || ' ' || link, '|') from ntf.in_app_items where user_id = $1 and event_code like '%cancelled'", Ct, r.EmployeeUser));
        Assert.Equal("workflow.request_cancelled", await _h.ScalarAsync<string>("select string_agg(event_code, '|') from ntf.in_app_items where user_id = $1 and event_code like '%cancelled'", Ct, r.ManagerUser));

        // They hand it in again, as the message says; it is sent back, cancelled again, reworked and handed in: each time a review is there to decide it.
        await HandInAsync();
        var (review, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/return", new { comment = "Wrong meter" }, Ct)).Status);
        var returned = await _h.ScalarAsync<Guid>("select id from wf.workflow_instances where document_id = $1 and status = 'returned'", Ct, task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/wf/instances/{returned}/cancel", new { reason = "Left open" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "rework")).Status);
        await HandInAsync();
        var (last, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{last}/approve", new { comment = "Good" }, Ct)).Status);
        Assert.Equal("completed", await r.StatusAsync(task));
    }

    [Trait("Requirement", "FR-HRM-TFA-64")]
    [Trait("Requirement", "FR-HRM-TFA-46")]
    [Fact]
    public async Task FR_HRM_TFA_64_a_photograph_loses_its_gps_metadata_at_upload_and_only_the_assignee_and_reviewers_see_the_evidence()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(evidence: new { photos = 1 }), r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        var original = TaskRig.Photo();
        var up = await r.UploadAsync(r.EmployeeUser, task, original, "meter.jpg", "image/jpeg", "task_photo");
        Assert.True(up.Status == HttpStatusCode.Created, up.Body);

        // The stored file is the picture without its metadata: its checksum is that of the stripped bytes, never the original's.
        var stripped = ImageMetadata.Strip("jpeg", original)!;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(stripped)), await _h.ScalarAsync<string>("select checksum from doc.files where id = $1", Ct, up.Id!.Value));
        Assert.Equal((long)stripped.Length, await _h.ScalarAsync<long>("select size_bytes from doc.files where id = $1", Ct, up.Id!.Value));
        // The phone sent the file as not sensitive; the task's files are evidence, so the owner keeps it sensitive and every read of it is access-logged.
        Assert.True(await _h.ScalarAsync<bool>("select is_sensitive from doc.files where id = $1", Ct, up.Id!.Value));

        // A colleague who is not on the task cannot attach to it or read it; the outsider's manager cannot either.
        Assert.Equal(HttpStatusCode.NotFound, (await r.UploadAsync(r.OutsiderUser, task, original, "x.jpg", "image/jpeg", "task_photo")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.OtherManagerUser, task)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.ColleagueUser, task)).Status);

        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done" })).Status);
        var seen = await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/submissions", Ct); // the manager holds the evidence permission for the direct team
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        Assert.Contains(up.Id!.Value.ToString(), seen.Body, StringComparison.Ordinal);
        var download = await _h.GetAsync(r.ManagerUser, $"/api/doc/attachments/{up.Id!.Value}/content", Ct);
        Assert.True(download.Status == HttpStatusCode.OK, download.Body);
        Assert.Equal(1, await CountAsync("select count(*) from aud.access_log where entity_type = 'doc.files' and entity_id = $1 and actor_user_id = $2", up.Id!.Value, r.ManagerUser));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.OtherManagerUser, $"{TaskRig.Tasks}/{task}/submissions", Ct)).Status);

        // FR-XM-05, review S1.67a M3: what a submission carried is on legal hold from the submission; nobody deletes it afterwards, whatever happens to the task.
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, up.Id!.Value));
        var delete = await _h.DeleteAsync(r.EmployeeUser, $"/api/doc/attachments/{up.Id!.Value}", Ct);
        Assert.False(delete.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, delete.Body);
        var after = await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/submissions", Ct);
        Assert.Contains(up.Id!.Value.ToString(), after.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"removed\"", after.Body, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("select count(*) from doc.files where id = $1 and status = 'deleted'", up.Id!.Value));
    }

    [Trait("Requirement", "FR-HRM-TFA-09")]
    [Trait("Requirement", "FR-HRM-TFA-45")]
    [Trait("Requirement", "BR-TFA-B")]
    [Fact]
    public async Task FR_HRM_TFA_09_a_manager_assigns_only_within_scope_and_a_reviewer_is_never_an_assignee_or_the_assigner()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var draft = (await r.DraftAsync(type)).Json.GetProperty("id").GetGuid();
        var outside = await r.AssignAsync(draft, [r.Outsider]);
        Assert.Equal(HttpStatusCode.Forbidden, outside.Status);
        Assert.Contains("errors.hrm.task.assignee_out_of_scope", outside.Body, StringComparison.Ordinal);
        Assert.Equal("draft", await r.StatusAsync(draft));

        // A team assignment reaches the manager's current direct team, frozen.
        var check = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{draft}/assignment-check", new { assignees = new[] { new { kind = "team", id = r.Manager } } }, Ct);
        Assert.True(check.Status == HttpStatusCode.OK, check.Body);
        Assert.Equal(new[] { r.Colleague, r.Employee }.Order(), check.Json.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("employmentId").GetGuid()).Order());

        // BR-TFA-B, FR-XM-32: a named reviewer who is an assignee is refused.
        var named = await r.DraftAsync(type, extra: new { reviewerEmploymentId = r.Employee });
        var refused = await r.AssignAsync(named.Json.GetProperty("id").GetGuid(), [r.Employee]);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.task.reviewer_is_assignee", refused.Body, StringComparison.Ordinal);

        // The other manager sees nothing of this team's task; the employee sees their own and not their colleague's.
        var task = await r.AssignedAsync(type, r.Employee);
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.OtherManagerUser, task)).Status);
        var list = await _h.GetAsync(r.OtherManagerUser, $"{TaskRig.Tasks}?companyId={r.Org.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.DoesNotContain(task.ToString(), list.Body, StringComparison.Ordinal);
        Assert.Contains(task.ToString(), (await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}?companyId={r.Org.Company}", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(task.ToString(), (await _h.GetAsync(r.EmployeeUser, "/api/hrm/my/tasks", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(task.ToString(), (await _h.GetAsync(r.ColleagueUser, "/api/hrm/my/tasks", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-TFA-10")]
    [Fact]
    public async Task FR_HRM_TFA_10_assigning_warns_about_rest_days_as_dates_and_a_due_time_outside_the_shift()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        var due = r.Org.Today.AddDays(2);
        await r.Org.RosterAsync(r.Employee, await r.Org.ShiftAsync("09:00", "17:00"), due.AddDays(-1), due);
        var roster = await _h.ScalarAsync<Guid>("select id from hrm.rosters where company_id = $1 order by created_at desc limit 1", Ct, r.Org.Company);
        var rest = await _h.PutAsync(r.Org.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = r.Employee, workDate = due.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), dayType = "weekly_off", shiftId = (Guid?)null, reason = "Rest" } } }, Ct);
        Assert.True(rest.Status == HttpStatusCode.OK, rest.Body);

        async Task<List<System.Text.Json.JsonElement>> WarningsAsync(int hour)
        {
            var draft = await r.DraftAsync(type, extra: new { dueAt = new DateTimeOffset(due.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(5)).ToUniversalTime() });
            var check = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{draft.Json.GetProperty("id").GetGuid()}/assignment-check", new { assignees = new[] { new { kind = "employee", id = r.Employee } } }, Ct);
            Assert.True(check.Status == HttpStatusCode.OK, check.Body);
            return [.. check.Json.GetProperty("warnings").EnumerateArray()];
        }

        var late = await WarningsAsync(20);
        var restDays = late.Single(w => w.GetProperty("kind").GetString() == "rest_day");
        Assert.Equal(System.Text.Json.JsonValueKind.Array, restDays.GetProperty("days").ValueKind);
        var outside = late.Single(w => w.GetProperty("kind").GetString() == "outside_shift");
        Assert.StartsWith("09:00", outside.GetProperty("start").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("17:00", outside.GetProperty("end").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(await WarningsAsync(12), w => w.GetProperty("kind").GetString() == "outside_shift");
    }

    [Trait("Requirement", "FR-HRM-TFA-16")]
    [Trait("Requirement", "FR-HRM-TFA-17")]
    [Fact]
    public async Task FR_HRM_TFA_16_the_api_refuses_moves_outside_the_table_asks_reasons_and_serialises_parallel_moves()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ActAsync(r.EmployeeUser, task, "start")).Status); // assigned → in progress needs the acknowledgement first
        Assert.Equal(HttpStatusCode.Forbidden, (await r.ActAsync(r.EmployeeUser, task, "cancel", new { reason = "no" })).Status); // the assignee does not cancel
        Assert.Equal(HttpStatusCode.Forbidden, (await r.ActAsync(r.ManagerUser, task, "acknowledge")).Status); // nor does the manager acknowledge for them (BR-TFA-A)
        var noReason = await r.ActAsync(r.ManagerUser, task, "hold");
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        Assert.Contains("errors.hrm.task.reason_required", noReason.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await r.ActAsync(r.ManagerUser, task, "approve")).Status); // no such route: a review decision is only the workflow's (TFA-24)

        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "acknowledge")).Status);

        // Two starts at once: the row lock lets one through; the other finds the task already in progress.
        var both = await Task.WhenAll(r.ActAsync(r.EmployeeUser, task, "start"), r.ActAsync(r.EmployeeUser, task, "start"));
        Assert.Single(both, a => a.Status == HttpStatusCode.OK);
        Assert.Single(both, a => a.Status == HttpStatusCode.BadRequest);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_activity where task_id = $1 and kind = 'status' and to_status = 'in_progress'", task));

        // On hold by the assignee with a reason, resumed, cancelled by the manager with a reason: the closure reason is kept, and the closed task moves no more.
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "hold", new { reason = "Waiting for the customer" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "resume")).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ManagerUser, task, "cancel", new { reason = "Customer cancelled the visit" })).Status);
        Assert.Equal("closed|cancelled", await _h.ScalarAsync<string>("select status || '|' || closure_reason from hrm.tasks where id = $1", Ct, task));
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ActAsync(r.ManagerUser, task, "reopen", new { reason = "x" })).Status);

        // The history is append-only: the database refuses a change to it.
        var ex = await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.task_activity set comment = 'edited' where task_id = $1", Ct, task));
        Assert.NotNull(ex.SqlState);
    }

    [Trait("Requirement", "FR-HRM-TFA-06")]
    [Trait("Requirement", "FR-HRM-TFA-11")]
    [Trait("Requirement", "FR-HRM-TFA-14")]
    [Fact]
    public async Task FR_HRM_TFA_14_shared_tasks_reassignment_keeps_history_and_a_dependency_blocks_the_start()
    {
        var r = await TaskRig.CreateAsync(_h);
        var shared = await r.TypeAsync(mode: "shared");
        var task = await r.AssignedAsync(shared, r.Employee, r.Colleague);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.task_assignees where task_id = $1 and active", task));
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ColleagueUser, task, "acknowledge")).Status); // either person may act on a shared task

        var moved = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/reassign", new { fromEmploymentId = r.Colleague, toEmploymentId = r.Outsider, reason = "Moved team" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, moved.Status); // the new person is outside the manager's scope
        var (third, thirdUser) = await r.Org.HireAsync("employee", r.Manager);
        moved = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/reassign", new { fromEmploymentId = r.Colleague, toEmploymentId = third, reason = "Colleague on leave" }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        Assert.Equal("Colleague on leave", await _h.ScalarAsync<string>("select ended_reason from hrm.task_assignees where task_id = $1 and employment_id = $2", Ct, task, r.Colleague));
        Assert.Equal(HttpStatusCode.NotFound, (await r.ActAsync(r.ColleagueUser, task, "hold", new { reason = "x" })).Status); // no longer on it
        // R-992, review S1.67a M2: a person taken off the task no longer reads it, its history or its evidence.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{task}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{task}/history", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ColleagueUser, $"{TaskRig.Tasks}/{task}/submissions", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(thirdUser, task, "start")).Status);

        // TFA-06: a task that waits for this one cannot start before this one is completed.
        var waiting = await r.DraftAsync(shared, extra: new { dependsOn = new[] { task }, blockStart = true });
        var next = waiting.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await r.AssignAsync(next, [r.Employee])).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, next, "acknowledge")).Status);
        var blocked = await r.ActAsync(r.EmployeeUser, next, "start");
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Contains("errors.hrm.task.dependency_open", blocked.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-TFA-34")]
    [Trait("Requirement", "FR-HRM-OFF-06")]
    [Trait("Requirement", "FR-HRM-OFF-07")]
    [Fact]
    public async Task FR_HRM_OFF_07_a_queued_submit_replayed_makes_one_result_and_a_queued_action_on_a_cancelled_task_is_a_conflict_kept_as_a_comment()
    {
        var r = await TaskRig.CreateAsync(_h);
        var phone = await r.PhoneTokenAsync(r.EmployeeUser);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        Assert.Equal(HttpStatusCode.OK, (await r.PhoneAsync(phone, task, "acknowledge", new { }, "k-ack-" + task)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.PhoneAsync(phone, task, "start", new { }, "k-start-" + task)).Status);
        var key = "k-submit-" + task;
        var first = await r.PhoneAsync(phone, task, "submit", new { summary = "Done offline" }, key);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var replay = await r.PhoneAsync(phone, task, "submit", new { summary = "Done offline" }, key);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_submissions where task_id = $1", task));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_activity where task_id = $1 and to_status = 'submitted'", task));

        // The manager cancels a second task while the person is offline; the person's queued progress arrives later: conflict, the server's version wins, the text is kept.
        var other = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        Assert.Equal(HttpStatusCode.OK, (await r.PhoneAsync(phone, other, "acknowledge", new { }, "k-ack2-" + other)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.PhoneAsync(phone, other, "start", new { }, "k-start2-" + other)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.ManagerUser, other, "cancel", new { reason = "Not needed" })).Status);
        var late = await r.PhoneAsync(phone, other, "progress", new { comment = "Half the floors inspected", workMinutes = 40 }, "k-prog-" + other);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Contains("errors.hrm.task.changed", late.Body, StringComparison.Ordinal);
        Assert.Equal("closed", late.Json.GetProperty("status").GetString());
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.task_activity where task_id = $1 and kind = 'comment' and comment = 'Half the floors inspected'", other));
        Assert.Equal("conflict", await _h.ScalarAsync<string>("select outcome from itg.client_actions where idempotency_key = $1", Ct, "k-prog-" + other));
    }

    [Trait("Requirement", "FR-HRM-TFA-07")]
    [Trait("Requirement", "FR-HRM-TFA-08")]
    [Trait("Requirement", "FR-HRM-TFA-66")]
    [Fact]
    public async Task FR_HRM_TFA_66_types_and_templates_are_versioned_and_move_as_a_package()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync(evidence: new { photos = 1 });
        var v1 = await _h.ScalarAsync<Guid>("select id from hrm.task_types where company_id = $1 and code = $2", Ct, r.Org.Company, type);
        var template = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-templates", new
        {
            companyId = r.Org.Company, code = TaskRig.Code("m"), name = new { en = "Meter visit", ur = "میٹر کا دورہ" }, typeCode = type, title = "Visit the meter", priority = "normal",
            checkpoints = new[] { new { title = "Photograph", required = true } },
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);

        // A task made now keeps version 1; a new version supersedes it without touching the task.
        var task = (await r.DraftAsync(type, extra: new { templateCode = template.Text("code"), title = (string?)null })).Json;
        Assert.Equal("Visit the meter", task.GetProperty("title").GetString());
        var v2 = await _h.PostAsync(r.Org.Hr, $"/api/hrm/task-types/{v1}/versions", new { name = new { en = "Site visit v2" }, evidenceRules = new { photos = 3 } }, Ct);
        Assert.True(v2.Status == HttpStatusCode.Created, v2.Body);
        Assert.Equal(2, v2.Json.GetProperty("versionNo").GetInt32());
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.task_types where id = $1", Ct, v1));
        Assert.Equal(1, task.GetProperty("evidenceRules").GetProperty("photos").GetInt32());

        var export = await _h.GetAsync(r.Org.Hr, $"/api/hrm/task-setup/export?companyId={r.Org.Company}", Ct);
        Assert.True(export.Status == HttpStatusCode.OK, export.Body);
        var company = await _h.CompanyAsync(Ct);
        var preview = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-setup/import", new { companyId = company, package = export.Json, preview = true }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.task_types where company_id = $1", company));
        var imported = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-setup/import", new { companyId = company, package = export.Json }, Ct);
        Assert.True(imported.Status == HttpStatusCode.OK, imported.Body);
        Assert.Equal(3, await _h.ScalarAsync<int>("select (evidence_rules ->> 'photos')::int from hrm.task_types where company_id = $1 and code = $2 and status = 'active'", Ct, company, type));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Org.Hr, "/api/hrm/task-setup/import", new { companyId = company, package = new { format = "other" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ManagerUser, "/api/hrm/task-types", new { companyId = r.Org.Company, code = "x", name = new { en = "x" } }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-36")]
    [Fact]
    public async Task FR_HRM_TFA_36_the_assignee_reads_the_reasons_for_cannot_perform_but_a_person_without_task_rights_does_not()
    {
        var r = await TaskRig.CreateAsync(_h);
        var list = await _h.GetAsync(r.EmployeeUser, "/api/hrm/task-blockers", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var codes = list.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
        Assert.Contains("site_closed", codes); // the shipped list the "cannot be performed" report is judged against
        Assert.All(list.Json.GetProperty("items").EnumerateArray(), i => Assert.False(string.IsNullOrEmpty(i.GetProperty("label").GetProperty("en").GetString())));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Hr, "/api/hrm/task-blockers", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-36")]
    [Trait("Requirement", "FR-HRM-TFA-53")]
    [Trait("Requirement", "FR-HRM-TFA-21")]
    [Fact]
    public async Task FR_HRM_TFA_36_cannot_perform_goes_to_the_assigner_reviewers_notes_stay_hidden_from_the_assignee_and_reopen_needs_the_permission()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ActAsync(r.EmployeeUser, task, "cannot-perform", new { blocker = "made_up" })).Status);
        var blocked = await r.ActAsync(r.EmployeeUser, task, "cannot-perform", new { blocker = "site_closed", comment = "Gate locked" });
        Assert.True(blocked.Status == HttpStatusCode.Created, blocked.Body);
        Assert.Equal("site_closed", await _h.ScalarAsync<string>("select blocked_reason from hrm.tasks where id = $1", Ct, task));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.cannot_perform' and aggregate_id = $1", task));

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "Check with the landlord", visibility = "reviewers" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "Will try tomorrow" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "x", visibility = "reviewers" }, Ct)).Status);
        var mine = await _h.GetAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/history", Ct);
        Assert.DoesNotContain("Check with the landlord", mine.Body, StringComparison.Ordinal);
        Assert.Contains("Will try tomorrow", mine.Body, StringComparison.Ordinal);
        Assert.Contains("Check with the landlord", (await _h.GetAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/history", Ct)).Body, StringComparison.Ordinal);

        // Approved, the line manager (no reopen permission) cannot reopen it; HR can, with a reason; it is then worked again.
        await r.StartedAsync(r.EmployeeUser, task);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(task);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.ActAsync(r.ManagerUser, task, "reopen", new { reason = "Wrong meter" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await r.ActAsync(r.Org.Hr, task, "reopen")).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.Org.Hr, task, "reopen", new { reason = "Wrong meter" })).Status);
        Assert.Equal("in_progress", await r.StatusAsync(task));
    }
}
