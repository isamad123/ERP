#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// The map of task events, the evidence retention and the person's own copy of their task data (slice S1.67b items 13 and 15; FR-HRM-TFA-44, -47, -52, -54, -62, -63;
/// R-1053, R-1056): events are counted by area for those who may see the map, a single point needs the location permission, stays inside the scope and is logged, the
/// senior-management map is off until the tenant switches it on and never shows a point; evidence files are destroyed only after the set months, a file under a hold set by a
/// person stays, and the portable copy of a person holds their tasks and what they wrote.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskMapEvidenceTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "tmap", services: LocationLogs.AddTo);
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await LocationRig.LicenseAsync(fx, _h.Code);
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> StartedAtAsync(LocationRig geo, (decimal Lat, decimal Lon) at, string? reason = null)
    {
        var type = TaskRig.Code("m");
        var made = await _h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new { companyId = geo.Org.Company, code = type, name = new { en = "Gate check " + type }, locationPolicy = new { events = new[] { "start" }, outOfArea = "flag", requiresAssignedLocation = true } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var draft = await _h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new { companyId = geo.Org.Company, typeCode = type, title = "Inspect the gate", dueAt = _h.Clock.UtcNow.AddDays(1), assignedLocation = new { siteId = geo.Site } }, Ct);
        var task = draft.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/assign", new { assignees = new[] { new { kind = "employee", id = geo.Employment } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/acknowledge", new { }, Ct)).Status);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), geo.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{TaskRig.Tasks}/{task}/start")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { location = new { status = "ok", latitude = at.Lat, longitude = at.Lon, accuracyM = 10m, mockLocation = false, reason } }, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", "tm-" + Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return task;
    }

    private async Task HeldSettingAsync(string layer, Guid? scope, string key, object value)
    {
        var first = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(first, "/api/cfg/settings/" + key, layer == "tenant" ? new { layer, value, reason = "test" } : new { layer, scopeId = scope, value, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { comment = "ok" }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-47")]
    [Trait("Requirement", "FR-HRM-TFA-52")]
    [Trait("Requirement", "FR-HRM-TFA-54")]
    [Fact]
    public async Task FR_HRM_TFA_52_events_are_counted_by_area_a_single_point_needs_the_location_permission_and_is_logged_and_the_executive_map_waits_for_the_switch()
    {
        var geo = await LocationRig.CreateAsync(_h, retentionMonths: 6, gridDecimals: 3);
        var inside = await StartedAtAsync(geo, LocationRig.Centre);
        var far = LocationRig.North(400m);
        await StartedAtAsync(geo, far, "Customer asked me to come here");
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.location_evidence where task_id = $1 and subject_kind = 'task_event' and result = 'inside'", Ct, inside));

        // Aggregated: results by place and rounded cell; no position anywhere in the answer.
        var map = await _h.GetAsync(geo.Org.Hr, $"/api/hrm/task-map?companyId={geo.Org.Company}", Ct);
        Assert.True(map.Status == HttpStatusCode.OK, map.Body);
        Assert.Equal("aggregated", map.Json.GetProperty("mode").GetString());
        var byResult = map.Json.GetProperty("byResult").EnumerateArray().ToDictionary(r => r.GetProperty("result").GetString()!, r => r.GetProperty("count").GetInt32());
        Assert.Equal(1, byResult["inside"]);
        Assert.Equal(1, byResult["outside"]);
        Assert.True(map.Json.GetProperty("byCell").GetArrayLength() >= 1);
        Assert.DoesNotContain("latitude", map.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(LocationRig.Centre.Lat.ToString(CultureInfo.InvariantCulture), map.Body, StringComparison.Ordinal);

        // The line manager sees the aggregate of the team, but not a single point (no location permission); HR sees points, and each view is logged.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(geo.ManagerUser, $"/api/hrm/task-map?companyId={geo.Org.Company}", Ct)).Status);
        var refused = await _h.GetAsync(geo.ManagerUser, $"/api/hrm/task-map?companyId={geo.Org.Company}&detail=true", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.DoesNotContain(LocationRig.Centre.Lat.ToString(CultureInfo.InvariantCulture), refused.Body, StringComparison.Ordinal);
        var logged = await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1", Ct, geo.Org.Hr);
        var points = await _h.GetAsync(geo.Org.Hr, $"/api/hrm/task-map?companyId={geo.Org.Company}&detail=true", Ct);
        Assert.True(points.Status == HttpStatusCode.OK, points.Body);
        Assert.Equal("points", points.Json.GetProperty("mode").GetString());
        Assert.Equal(2, points.Json.GetProperty("total").GetInt32());
        var shown = points.Json.GetProperty("points").EnumerateArray().Single(p => p.GetProperty("taskId").GetGuid() == inside);
        Assert.InRange(shown.GetProperty("latitude").GetDecimal(), LocationRig.Centre.Lat - 0.0001m, LocationRig.Centre.Lat + 0.0001m);
        Assert.DoesNotContain("employment", points.Body, StringComparison.OrdinalIgnoreCase); // the person is not named on the map
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1", Ct, geo.Org.Hr) > logged); // TFA-62: a view of positions is logged
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence' and view_scope like '%view=task_map'", Ct, geo.Org.Hr)); // X1 (R-3332): with what it covered
        // S1.81c (R-1929): the permission alone opens no point for a role that hides restricted fields.
        var hiding = await _h.UserAsync(Ct);
        await _h.AssignAsync(hiding, await _h.RoleAsync(Ct, ["hrm.tasks.map", "hrm.tasks.view_location"], [("*", "all")], [("*", "class:restricted", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        var none = await _h.GetAsync(hiding, $"/api/hrm/task-map?companyId={geo.Org.Company}&detail=true", Ct);
        Assert.True(none.Status == HttpStatusCode.OK, none.Body);
        Assert.Equal(0, none.Json.GetProperty("total").GetInt32());

        // A task's own page and lists never carry the position (DAT-03).
        Assert.DoesNotContain(LocationRig.Centre.Lat.ToString(CultureInfo.InvariantCulture), (await _h.GetAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{inside}", Ct)).Body, StringComparison.Ordinal);

        // Senior management: nothing while the tenant switch is off, aggregated only once it is on, and never a point.
        var role = await _h.RoleAsync(Ct, ["hrm.tasks.map_executive"], [("hrm.tasks", "all")]);
        var senior = await _h.UserAsync(Ct);
        await _h.AssignAsync(senior, role, null, _h.Today.AddDays(-1), null, Ct);
        var off = await _h.GetAsync(senior, $"/api/hrm/task-map?companyId={geo.Org.Company}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, off.Status);
        Assert.Contains("errors.hrm.task.map_executive_off", off.Body, StringComparison.Ordinal);
        await HeldSettingAsync("tenant", null, "hrm.tfa.executive_map_enabled", true);
        var on = await _h.GetAsync(senior, $"/api/hrm/task-map?companyId={geo.Org.Company}", Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        Assert.True(on.Json.GetProperty("executive").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(senior, $"/api/hrm/task-map?companyId={geo.Org.Company}&detail=true", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(geo.User, $"/api/hrm/task-map?companyId={geo.Org.Company}", Ct)).Status); // the employee holds no map permission
    }

    [Trait("Requirement", "FR-HRM-TFA-63")]
    [Trait("Requirement", "FR-HRM-TFA-44")]
    [Fact]
    public async Task FR_HRM_TFA_63_evidence_files_go_after_the_set_months_a_hold_set_by_a_person_keeps_a_file_and_the_task_history_stays()
    {
        var r = await TaskRig.CreateAsync(_h);
        var type = await r.TypeAsync();
        async Task<(Guid Task, Guid File)> ClosedWithEvidenceAsync()
        {
            var task = await r.AssignedAsync(type, r.Employee);
            await r.StartedAsync(r.EmployeeUser, task);
            var up = await r.UploadAsync(r.EmployeeUser, task, TaskRig.Photo(), "meter.jpg", "image/jpeg", "task_photo");
            Assert.Equal(HttpStatusCode.Created, up.Status);
            Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done", fileIds = new[] { up.Id } })).Status);
            var (review, _) = await r.ReviewTaskAsync(task);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
            var closed = await r.ActAsync(r.ManagerUser, task, "close", new { reason = "Archived" });
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
            Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, up.Id), "the submission protects its file (S1.67a review M3)");
            return (task, up.Id!.Value);
        }

        var (plain, plainFile) = await ClosedWithEvidenceAsync();
        var (held, heldFile) = await ClosedWithEvidenceAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var hold = await _h.PutAsync(admin, $"/api/doc/attachments/{heldFile}/legal-hold", new { hold = true, reason = "Dispute with the customer" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.NoContent, hold.Body);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker(extra: services =>
        {
            services.RemoveAll<IFileStore>();
            services.AddSingleton<IFileStore>(new LocalFolderFileStore(_h.FilesRoot)); // the worker reads and destroys the files the API stored
        });

        async Task PurgeAsync()
        {
            await rig.QueueAsync("hrm.task_evidence_purge", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        // Unset: nothing goes, however old.
        _h.Clock.Advance(TimeSpan.FromDays(400));
        await PurgeAsync();
        Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, plainFile));

        // Set to 12 months: a task closed 400 days ago is due; the file under a hold set by a person stays, the other goes; the history stays.
        await HeldSettingAsync("company", r.Org.Company, "hrm.tfa.evidence_retention_months", 12);
        await PurgeAsync();
        Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, plainFile));
        Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, heldFile));
        Assert.True(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, heldFile));
        Assert.Equal("Dispute with the customer", await _h.ScalarAsync<string>("select legal_hold_reason from doc.files where id = $1", Ct, heldFile));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1 and kind = 'evidence'", Ct, plain));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1 and kind = 'evidence'", Ct, held));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1", Ct, plain) >= 6);
        var submissions = await _h.GetAsync(r.Org.Hr, $"{TaskRig.Tasks}/{plain}/submissions", Ct);
        Assert.Contains("\"scan\":\"removed\"", submissions.Body, StringComparison.Ordinal); // the file shows as removed, the submission stays
        await PurgeAsync();
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1 and kind = 'evidence'", Ct, plain)); // once
    }

    [Trait("Requirement", "FR-HRM-TFA-44")]
    [Fact]
    public async Task R3094_FR_HRM_TFA_44_a_file_a_person_held_before_it_was_submitted_is_protected_by_the_submission_too()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        var file = (await r.UploadAsync(r.EmployeeUser, task, TaskRig.Photo(), "meter.jpg", "image/jpeg", "task_photo")).Id!.Value;
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(admin, $"/api/doc/attachments/{file}/legal-hold", new { hold = true, reason = "Dispute" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, task, "submit", new { summary = "Done", fileIds = new[] { file } })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(admin, $"/api/doc/attachments/{file}/legal-hold", new { hold = false }, Ct)).Status);
        Assert.StartsWith($"hrm.tasks/{task}/", await _h.ScalarAsync<string>("select legal_hold_reason from doc.files where id = $1 and legal_hold", Ct, file), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(admin, $"/api/doc/attachments/{file}/legal-hold", new { hold = false }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-TFA-62")]
    [Fact]
    public async Task FR_HRM_TFA_62_the_portable_copy_of_a_person_holds_their_tasks_and_what_they_wrote_and_nothing_a_reviewer_noted()
    {
        var r = await TaskRig.CreateAsync(_h);
        var task = await r.AssignedAsync(await r.TypeAsync(), r.Employee);
        await r.StartedAsync(r.EmployeeUser, task);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.EmployeeUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "My own comment on the meter", visibility = "all" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "Reviewer words about the person", visibility = "reviewers" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{task}/comments", new { text = "Manager words for all", visibility = "all" }, Ct)).Status);

        var asked = await _h.PostAsync(r.EmployeeUser, "/api/hrm/me/data-export", new { reason = "TEST portability of my data", language = "en" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        var wf = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.privacy_request' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, request);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Approver, $"/api/wf/tasks/{wf}/approve", new { comment = "ok", reason = "ok" }, Ct)).Status);
        var done = await _h.PostAsync(r.Org.Hr, $"/api/hrm/privacy-requests/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        var json = done.Json.GetProperty("files").EnumerateArray().Select(f => f.GetGuid()).Last();
        var copy = await _h.GetAsync(r.EmployeeUser, $"/api/doc/attachments/{json}/content", Ct);
        Assert.True(copy.Status == HttpStatusCode.OK, copy.Body);
        var no = await _h.ScalarAsync<string>("select task_no from hrm.tasks where id = $1", Ct, task);
        Assert.Contains(no, copy.Body, StringComparison.Ordinal); // the task they work on
        Assert.Contains("My own comment on the meter", copy.Body, StringComparison.Ordinal); // what they wrote
        Assert.DoesNotContain("Reviewer words", copy.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Manager words", copy.Body, StringComparison.Ordinal); // what others wrote is not theirs to export
        Assert.Contains("\"tasks\"", copy.Body, StringComparison.Ordinal); // the category
        Assert.DoesNotContain("latitude", copy.Body, StringComparison.Ordinal);
    }
}
