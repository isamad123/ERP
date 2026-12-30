#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// The location of task events and field duty (slice S1.67a Build items 8 and 9; FR-HRM-TFA-35, -37 to -43, BR-TFA-C, DAT-03, FR-HRM-ATT-39) on the S1.64 location rig: a
/// factory site with a 100 m circle, location switched on with a retention, a published notice the employee acknowledged, and a phone session. A task captures a position
/// only at the events its policy names; out of area it refuses, flags with a reason or keeps the position unvalidated by policy; switched off it keeps time only; the
/// evidence lives in the S1.64 evidence table apart from the task; a field-duty assignment lets a mode D punch at the assigned site through.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskLocationTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "tgeo", services: LocationLogs.AddTo);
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

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<(LocationRig Geo, Guid Task)> TaskAtSiteAsync(object policy, object? place = null, object? policyOfAttendance = null, int retention = 6)
    {
        var geo = await LocationRig.CreateAsync(_h, policyOfAttendance, retentionMonths: retention);
        var type = await TypeAsync(geo, policy);
        var draft = await _h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new
        {
            companyId = geo.Org.Company, typeCode = type, title = "Inspect the factory gate", dueAt = _h.Clock.UtcNow.AddDays(1), assignedLocation = place ?? new { siteId = geo.Site },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var task = draft.Json.GetProperty("id").GetGuid();
        var assigned = await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/assign", new { assignees = new[] { new { kind = "employee", id = geo.Employment } } }, Ct);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/acknowledge", new { }, Ct)).Status);
        return (geo, task);
    }

    private async Task<string> TypeAsync(LocationRig geo, object policy)
    {
        var code = TaskRig.Code("g");
        var made = await _h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new { companyId = geo.Org.Company, code, name = new { en = "Gate check " + code }, locationPolicy = policy }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return code;
    }

    private async Task<Answer> PhoneAsync(LocationRig geo, Guid task, string action, object body) =>
        await Send(geo, task, action, body, "tl-" + Guid.NewGuid().ToString("N"));

    private async Task<Answer> Send(LocationRig geo, Guid task, string action, object body, string key)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), geo.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{TaskRig.Tasks}/{task}/{action}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static object At((decimal Lat, decimal Lon) p, string? reason = null, bool mock = false) =>
        new { status = "ok", latitude = p.Lat, longitude = p.Lon, accuracyM = 10m, mockLocation = mock, reason };

    [Trait("Requirement", "FR-HRM-TFA-37")]
    [Trait("Requirement", "FR-HRM-TFA-39")]
    [Trait("Requirement", "FR-HRM-TFA-41")]
    [Trait("Requirement", "FR-HRM-DAT-03")]
    [Fact]
    public async Task FR_HRM_TFA_41_block_refuses_a_start_outside_the_site_and_an_inside_start_keeps_sealed_evidence_apart_from_the_task()
    {
        var (geo, task) = await TaskAtSiteAsync(new { events = new[] { "start", "submission" }, outOfArea = "block", requiresAssignedLocation = true });
        var far = LocationRig.North(400m);
        var refused = await PhoneAsync(geo, task, "start", new { location = At(far) });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.task.location.outside", refused.Body, StringComparison.Ordinal);
        Assert.InRange(refused.Json.GetProperty("distanceM").GetDecimal(), 299m, 301m);
        Assert.DoesNotContain(far.Lat.ToString(CultureInfo.InvariantCulture), refused.Body, StringComparison.Ordinal);
        Assert.Equal("acknowledged", await _h.ScalarAsync<string>("select status from hrm.tasks where id = $1", Ct, task));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where task_id = $1", task));

        // From a browser (no phone) the location step is refused: a position is taken only by the registered phone.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/start", new { }, Ct)).Status);

        var near = LocationRig.North(20m);
        var inside = await PhoneAsync(geo, task, "start", new { location = At(near) });
        Assert.True(inside.Status == HttpStatusCode.OK, inside.Body);
        Assert.Equal("inside", inside.Json.GetProperty("location").GetProperty("result").GetString());
        var row = await _h.ScalarAsync<string>("select row_to_json(v)::text from hrm.location_evidence v where task_id = $1", Ct, task);
        using var ev = JsonDocument.Parse(row);
        Assert.Equal("task_event", ev.RootElement.GetProperty("subject_kind").GetString());
        Assert.Equal("start", ev.RootElement.GetProperty("task_event_kind").GetString());
        Assert.Equal(JsonValueKind.Null, ev.RootElement.GetProperty("mode").ValueKind);
        Assert.Equal(JsonValueKind.String, ev.RootElement.GetProperty("position").ValueKind); // sealed bytes, kept while the retention is set
        Assert.DoesNotContain(near.Lat.ToString(CultureInfo.InvariantCulture), row, StringComparison.Ordinal); // only the sealed bytes, never the position in clear
        Assert.Equal(geo.Site, ev.RootElement.GetProperty("site_id").GetGuid());
        var activity = ev.RootElement.GetProperty("event_id").GetGuid();
        Assert.Equal("in_progress", await _h.ScalarAsync<string>("select to_status from hrm.task_activity where id = $1", Ct, activity)); // the event is the history row

        // TFA-38: progress takes no position under this policy: one sent is refused, none sent is fine and keeps nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await PhoneAsync(geo, task, "progress", new { comment = "Half done", location = At(LocationRig.North(10m)) })).Status);
        Assert.Equal(HttpStatusCode.Created, (await PhoneAsync(geo, task, "progress", new { comment = "Half done" })).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_evidence where task_id = $1", task));

        // R-806, PRV-02: no position or boundary reaches a log line.
        Assert.DoesNotContain(LocationLogs.Instance.Lines, l => l.Contains(far.Lat.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) || l.Contains(near.Lat.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Trait("Requirement", "FR-HRM-TFA-41")]
    [Trait("Requirement", "FR-HRM-TFA-42")]
    [Trait("Requirement", "BR-TFA-C")]
    [Fact]
    public async Task FR_HRM_TFA_41_flag_asks_a_reason_outside_accept_keeps_it_unvalidated_and_a_mock_or_missing_position_is_flagged()
    {
        var point = new { latitude = LocationRig.Centre.Lat, longitude = LocationRig.Centre.Lon, radiusM = 50m };
        var (geo, flagged) = await TaskAtSiteAsync(new { events = new[] { "start" }, outOfArea = "flag" }, place: point);
        var away = LocationRig.North(200m);
        var noReason = await PhoneAsync(geo, flagged, "start", new { location = At(away) });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        Assert.Contains("errors.hrm.task.location.reason_required", noReason.Body, StringComparison.Ordinal);
        var started = await PhoneAsync(geo, flagged, "start", new { location = At(away, "The gate moved to the back street") });
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        var location = started.Json.GetProperty("location");
        Assert.Equal("outside", location.GetProperty("result").GetString());
        Assert.True(location.GetProperty("flagged").GetBoolean());
        Assert.InRange(location.GetProperty("distanceM").GetDecimal(), 149m, 151m);

        // Accept: kept without validation, never flagged as outside.
        var acceptType = await TypeAsync(geo, new { events = new[] { "start" }, outOfArea = "accept" });
        var accept = await NewTaskAsync(geo, acceptType, point);
        var kept = await PhoneAsync(geo, accept, "start", new { location = At(LocationRig.North(5000m)) });
        Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
        Assert.Equal("not_validated", kept.Json.GetProperty("location").GetProperty("result").GetString());

        // BR-TFA-C and TFA-42: no position or a mock one is flagged, never a silent pass.
        var mockTask = await NewTaskAsync(geo, acceptType, point);
        var mock = await PhoneAsync(geo, mockTask, "start", new { location = At(LocationRig.North(5m), mock: true) });
        Assert.Equal("mock_suspected", mock.Json.GetProperty("location").GetProperty("result").GetString());
        Assert.True(mock.Json.GetProperty("location").GetProperty("flagged").GetBoolean());
        var noFix = await NewTaskAsync(geo, acceptType, point);
        var missing = await PhoneAsync(geo, noFix, "start", new { location = new { status = "unavailable" } });
        Assert.Equal("location_unavailable", missing.Json.GetProperty("location").GetProperty("result").GetString());
        Assert.True(missing.Json.GetProperty("location").GetProperty("flagged").GetBoolean());
    }

    [Fact]
    public async Task Review_S184_M3_FR_HRM_ATT_72_the_history_of_a_task_gives_the_metres_only_to_the_assignee_and_readers_of_the_evidence()
    {
        var point = new { latitude = LocationRig.Centre.Lat, longitude = LocationRig.Centre.Lon, radiusM = 50m };
        var (geo, task) = await TaskAtSiteAsync(new { events = new[] { "start" }, outOfArea = "flag" }, place: point);
        var started = await PhoneAsync(geo, task, "start", new { location = At(LocationRig.North(200m), "The gate moved to the back street") });
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        foreach (var (user, metres) in new[] { (geo.User, true), (geo.Org.Hr, true), (geo.ManagerUser, false), (await _h.UserAsync(Ct, null, "auditor"), false) })
        {
            var history = await _h.GetAsync(user, $"{TaskRig.Tasks}/{task}/history", Ct);
            Assert.True(history.Status == HttpStatusCode.OK, history.Body);
            Assert.Contains("\"location\":\"outside\"", history.Body, StringComparison.Ordinal); // the verdict stays for everybody
            Assert.Equal(metres, history.Body.Contains("distance_m", StringComparison.Ordinal));
        }
    }

    [Trait("Requirement", "FR-HRM-MOB-92")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Trait("Requirement", "FR-HRM-TFA-43")]
    [Fact]
    public async Task FR_HRM_MOB_92_the_assignee_reads_only_their_own_points_of_the_task_every_view_is_logged_and_nobody_else_is_told_it_exists()
    {
        var point = new { latitude = LocationRig.Centre.Lat, longitude = LocationRig.Centre.Lon, radiusM = 50m };
        var (geo, task) = await TaskAtSiteAsync(new { events = new[] { "start", "progress" }, outOfArea = "flag" }, place: point);
        var near = LocationRig.North(20m);
        Assert.Equal(HttpStatusCode.OK, (await PhoneAsync(geo, task, "start", new { location = At(near) })).Status);
        Assert.Equal(HttpStatusCode.Created, (await PhoneAsync(geo, task, "progress", new { comment = "Gate checked", location = new { status = "services_disabled" } })).Status);

        var logged = await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence'", geo.User);
        var mine = await _h.GetAsync(geo.User, $"{TaskRig.Tasks}/{task}/my-locations", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var items = mine.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var start = items.Single(i => i.GetProperty("eventKind").GetString() == "start"); // the harness clock stands still: both events share a capture time
        var progress = items.Single(i => i.GetProperty("eventKind").GetString() == "progress");
        Assert.Equal("inside", start.GetProperty("result").GetString());
        Assert.Equal(near.Lat, start.GetProperty("position").GetProperty("latitude").GetDecimal()); // ATT-79: the person's own position while the company keeps it
        Assert.Equal("services_disabled", progress.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, progress.GetProperty("position").ValueKind);
        Assert.Equal(logged + 1, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence'", geo.User));

        // The manager who assigned it, and anybody else, get "not found": this read is the assignee's own (the manager's map is S1.67b's, with its own permission).
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/my-locations", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(geo.User, $"{TaskRig.Tasks}/{Guid.NewGuid()}/my-locations", Ct)).Status);

        // Without a kept position (retention unset) the verdict is shown and no position, and nothing is logged.
        var (unkept, other) = await TaskAtSiteAsync(new { events = new[] { "start" }, outOfArea = "accept" }, place: point, retention: 0);
        Assert.Equal(HttpStatusCode.OK, (await PhoneAsync(unkept, other, "start", new { location = At(near) })).Status);
        var before = await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence'", unkept.User);
        var shown = await _h.GetAsync(unkept.User, $"{TaskRig.Tasks}/{other}/my-locations", Ct);
        Assert.Equal(JsonValueKind.Null, shown.Json.GetProperty("items")[0].GetProperty("position").ValueKind);
        Assert.Equal(before, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence'", unkept.User));
        Assert.DoesNotContain(LocationLogs.Instance.Lines, l => l.Contains(near.Lat.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Trait("Requirement", "FR-HRM-TFA-37")]
    [Trait("Requirement", "FR-HRM-TFA-38")]
    [Fact]
    public async Task FR_HRM_TFA_38_a_type_without_a_policy_takes_no_position_and_location_switched_off_keeps_time_only()
    {
        var geo = await LocationRig.CreateAsync(_h);
        var plain = await TypeAsync(geo, new { });
        var task = await NewTaskAsync(geo, plain, null);
        var refused = await PhoneAsync(geo, task, "start", new { location = At(LocationRig.North(5m)) });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.task.location.not_captured_for_event", refused.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/start", new { }, Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where task_id = $1", task));
        var shown = await _h.GetAsync(geo.User, $"{TaskRig.Tasks}/{task}", Ct);
        Assert.Equal(0, shown.Json.GetProperty("locationEvents").GetArrayLength()); // TFA-35: the person sees no event takes their position

        // With the company switch off, a capturing task keeps time only: started from a browser, nothing kept.
        var capturing = await TypeAsync(geo, new { events = new[] { "start" }, outOfArea = "block" });
        var off = await NewTaskAsync(geo, capturing, new { siteId = geo.Site });
        await geo.SettingAsync("hrm.att.location_enabled", false);
        var started = await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{off}/start", new { }, Ct);
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where task_id = $1", off));
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_ATT_39_a_field_duty_assignment_lets_a_mode_D_punch_at_the_assigned_site_through_and_nobody_assigns_their_own()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.900000m, 67.100000m);
        var there = (Lat: 24.900100m, Lon: 67.100000m);

        // Without an assignment, a punch at the customer's site is outside the person's sites: flagged for review (S1.64b).
        var before = await geo.PunchAsync("in", there, reason: "At the customer");
        Assert.True(before.Status == HttpStatusCode.Created, before.Body);
        Assert.True(LocationRig.Punch(before).GetProperty("flagged").GetBoolean());

        // The manager, given the HR administrator's role, makes the employee's field-duty assignment of the customer's site for today, but not one of their own (FR-XM-32).
        await _h.AssignAsync(geo.ManagerUser, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var self = await _h.PostAsync(geo.ManagerUser, "/api/hrm/field-duty-assignments", new { employmentId = geo.ManagerEmployment, validFrom = ReportOrg.Iso(geo.Org.Today), siteIds = new[] { customer } }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, self.Status);
        Assert.Contains("errors.hrm.field_duty.own", self.Body, StringComparison.Ordinal);
        var duty = await _h.PostAsync(geo.ManagerUser, "/api/hrm/field-duty-assignments", new { employmentId = geo.Employment, validFrom = ReportOrg.Iso(geo.Org.Today), siteIds = new[] { customer } }, Ct);
        Assert.True(duty.Status == HttpStatusCode.Created, duty.Body);
        Assert.Equal(geo.ManagerUser, await _h.ScalarAsync<Guid>("select approved_by from hrm.field_duty_assignments where id = $1", Ct, duty.Json.GetProperty("id").GetGuid()));

        _h.Clock.Advance(TimeSpan.FromMinutes(30)); // punches at one instant would be duplicates of each other
        var after = await geo.PunchAsync("out", there);
        Assert.True(after.Status == HttpStatusCode.Created, after.Body);
        Assert.False(LocationRig.Punch(after).GetProperty("flagged").GetBoolean());

        // Cancelled, the assignment covers nothing again.
        var cancelled = await _h.PostAsync(geo.Org.Hr, $"/api/hrm/field-duty-assignments/{duty.Json.GetProperty("id").GetGuid()}/cancel", new { reason = "Visit finished" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var again = await geo.PunchAsync("in", there, reason: "Back at the customer");
        Assert.True(LocationRig.Punch(again).GetProperty("flagged").GetBoolean());
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Fact]
    public async Task FR_HRM_ATT_39_FR_XM_32_an_open_task_of_a_field_duty_type_covers_its_assigned_location_and_never_the_punches_of_whoever_gave_it()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var code = TaskRig.Code("fd");
        var made = await _h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new { companyId = geo.Org.Company, code, name = new { en = "Field visit" }, fieldDuty = true }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var customer = (Lat: 24.950000m, Lon: 67.150000m);
        await NewTaskAsync(geo, code, new { latitude = customer.Lat, longitude = customer.Lon, radiusM = 200m });
        var punch = await geo.PunchAsync("in", (customer.Lat + 0.0005m, customer.Lon));
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        Assert.False(LocationRig.Punch(punch).GetProperty("flagged").GetBoolean());

        var mine = await _h.PostAsync(geo.User, "/api/hrm/field-duty-assignments", new { employmentId = geo.Employment, validFrom = ReportOrg.Iso(geo.Org.Today), siteIds = new[] { geo.Site } }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, mine.Status);

        // Review S1.67a M4 (R-1006, FR-XM-32): a task of a field-duty type never covers the punches of the person who made or assigned it (here by SQL, as if the
        // employee had assigned it to themselves) ...
        var task = await _h.ScalarAsync<Guid>("select t.id from hrm.tasks t join hrm.task_assignees a on a.task_id = t.id where a.employment_id = $1 order by t.created_at desc limit 1", Ct, geo.Employment);
        await _h.ExecAsync("update hrm.tasks set assigner_user_id = $2 where id = $1", Ct, task, geo.User);
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var own = await geo.PunchAsync("out", (customer.Lat + 0.0005m, customer.Lon), reason: "At the customer");
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);
        Assert.True(LocationRig.Punch(own).GetProperty("flagged").GetBoolean());

        // ... nor when they gave it by the sign-in of another employment (R-3952) ...
        var elsewhere = await _h.UserAsync(Ct);
        await _h.OnePersonAsync(geo.User, elsewhere, Ct);
        await _h.ExecAsync("update hrm.tasks set assigner_user_id = $2 where id = $1", Ct, task, elsewhere);
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var again = await geo.PunchAsync("in", (customer.Lat + 0.0005m, customer.Lon), reason: "At the customer");
        Assert.True(again.Status == HttpStatusCode.Created, again.Body);
        Assert.True(LocationRig.Punch(again).GetProperty("flagged").GetBoolean());

        // ... and nobody, an HR administrator included, assigns a field-duty task to their own employment.
        await _h.AssignAsync(geo.ManagerUser, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var draft = await _h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new { companyId = geo.Org.Company, typeCode = code, title = "Own visit", dueAt = _h.Clock.UtcNow.AddDays(1), assignedLocation = new { latitude = customer.Lat, longitude = customer.Lon, radiusM = 100_000m } }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var self = await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{draft.Json.GetProperty("id").GetGuid()}/assign", new { assignees = new[] { new { kind = "employee", id = geo.ManagerEmployment } } }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, self.Status);
        Assert.Contains("errors.hrm.field_duty.own", self.Body, StringComparison.Ordinal);
    }

    private async Task<Guid> NewTaskAsync(LocationRig geo, string type, object? place)
    {
        var draft = await _h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new { companyId = geo.Org.Company, typeCode = type, title = "Visit", dueAt = _h.Clock.UtcNow.AddDays(1), assignedLocation = place }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var task = draft.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/assign", new { assignees = new[] { new { kind = "employee", id = geo.Employment } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/acknowledge", new { }, Ct)).Status);
        return task;
    }

    /// <summary>A second attendance site of the company with a 150 m circle, active from today and applying to nobody.</summary>
    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task G25_FR_HRM_ATT_39_FR_XM_32_a_line_manager_enters_field_duty_for_the_direct_team_only()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.910000m, 67.110000m);
        var (colleague, _) = await geo.Org.HireAsync("employee");
        var today = ReportOrg.Iso(geo.Org.Today);
        Task<Answer> EnterAsync(Guid user, Guid employment) => _h.PostAsync(user, "/api/hrm/field-duty-assignments", new { employmentId = employment, validFrom = today, siteIds = new[] { customer } }, Ct);

        // The form gets the names of the company's sites with the right to enter field duty; the right to read sites and their boundaries stays with HR.
        var sites = await _h.GetAsync(geo.ManagerUser, $"/api/hrm/field-duty-assignments/sites?companyId={geo.Org.Company}", Ct);
        Assert.True(sites.Status == HttpStatusCode.OK, sites.Body);
        Assert.Contains(sites.Json.GetProperty("sites").EnumerateArray(), x => x.GetProperty("id").GetGuid() == customer && x.GetProperty("name").GetProperty("en").GetString() == "Customer");
        Assert.DoesNotContain("latitude", sites.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(geo.ManagerUser, LocationRig.Root + $"/sites?companyId={geo.Org.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(geo.User, $"/api/hrm/field-duty-assignments/sites?companyId={geo.Org.Company}", Ct)).Status);

        var duty = await EnterAsync(geo.ManagerUser, geo.Employment);
        Assert.True(duty.Status == HttpStatusCode.Created, duty.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await EnterAsync(geo.ManagerUser, colleague)).Status);
        Assert.Contains("errors.hrm.field_duty.own", (await EnterAsync(geo.ManagerUser, geo.ManagerEmployment)).Body, StringComparison.Ordinal);

        // The list names the sites it mentions, so whoever may read it reads places and not numbers; the manager ends what they entered.
        var list = await _h.GetAsync(geo.ManagerUser, $"/api/hrm/field-duty-assignments?companyId={geo.Org.Company}", Ct);
        Assert.Equal([geo.Employment], list.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("employmentId").GetGuid()));
        Web.WebAnswers.Same("field-duty", list.Json, "status");
        var id = duty.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(geo.User, $"/api/hrm/field-duty-assignments/{id}/cancel", new { reason = "Not me" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.ManagerUser, $"/api/hrm/field-duty-assignments/{id}/cancel", new { reason = "Visit moved" }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-14")]
    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-HRM-ATT-70")]
    [Fact]
    public async Task G25_FR_HRM_ATT_14_FR_HRM_ATT_39_FR_HRM_ATT_70_an_approved_request_opens_its_place_and_every_page_says_field_duty_instead_of_outside()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.920000m, 67.120000m);
        var there = (Lat: 24.920100m, Lon: 67.120000m);
        var today = ReportOrg.Iso(geo.Org.Today);
        Task<Answer> AskAsync(string kind, Guid? site) => _h.PostAsync(geo.User, "/api/hrm/attendance/duty-requests", new { kind, startDate = today, endDate = today, purpose = "Meter reading", siteId = site }, Ct);

        // The person chooses among the names of the company's sites; a place belongs to field duty only and is one of these sites.
        var places = await _h.GetAsync(geo.User, "/api/hrm/attendance/duty-places", Ct);
        Assert.True(places.Status == HttpStatusCode.OK, places.Body);
        Web.WebAnswers.Same("duty-places", places.Json);
        Assert.Contains(places.Json.GetProperty("sites").EnumerateArray(), x => x.GetProperty("id").GetGuid() == customer);
        Assert.Contains("errors.hrm.attendance.request.place_unknown", (await AskAsync("on_duty", customer)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.attendance.request.place_unknown", (await AskAsync("field_duty", Guid.NewGuid())).Body, StringComparison.Ordinal);
        var asked = await AskAsync("field_duty", customer);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.field_duty_assignments where duty_request_id = $1", request)); // asking opens nothing

        // The manager reads the place on the card and approves: the field duty is entered, with the manager as the person who allowed it.
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        Assert.Contains("Customer", (await _h.GetAsync(geo.ManagerUser, $"/api/wf/tasks/{task}", Ct)).Body, StringComparison.Ordinal);
        var approved = await _h.PostAsync(geo.ManagerUser, $"/api/wf/tasks/{task}/approve", new { comment = "Go" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal($"{geo.Employment}|{today}|{ReportOrg.Iso(geo.Org.Today.AddDays(1))}|{geo.ManagerUser}|active", await _h.ScalarAsync<string>(
            "select employment_id || '|' || valid_from || '|' || valid_to || '|' || approved_by || '|' || status from hrm.field_duty_assignments where duty_request_id = $1 and site_ids = jsonb_build_array($2::uuid)", Ct, request, customer));

        // The check-in there is accepted without a reason; its verdict against the person's own sites stays, and beside it stands that it was at the place of the field duty.
        var punch = await geo.PunchAsync("in", there);
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        var answer = LocationRig.Punch(punch);
        Assert.Equal((false, "outside", true), (answer.GetProperty("flagged").GetBoolean(), answer.GetProperty("result").GetString(), answer.GetProperty("atFieldDuty").GetBoolean()));
        var own = (await _h.GetAsync(geo.User, LocationRig.Root + "/my-locations", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.True(own.GetProperty("atFieldDuty").GetBoolean());
        var day = (await _h.GetAsync(geo.User, $"/api/hrm/me/attendance/days/{today}", Ct)).Json.GetProperty("events").EnumerateArray().Single();
        Assert.True(day.GetProperty("atFieldDuty").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(geo.Org.Hr, LocationRig.Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        var map = await MapAsync(geo, today);
        Assert.Equal((1, 0, 1), (map.GetProperty("counts").GetProperty("points").GetInt32(), map.GetProperty("counts").GetProperty("outside").GetInt32(), map.GetProperty("counts").GetProperty("atFieldDuty").GetInt32()));
        Assert.True(map.GetProperty("points")[0].GetProperty("atFieldDuty").GetBoolean());
        var report = (await _h.GetAsync(geo.Org.Hr, $"{LocationRig.Root}/reports/location_sites?companyId={geo.Org.Company}&from={today}&to={today}", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal((0, 1), (report.GetProperty("outside").GetInt32(), report.GetProperty("atFieldDuty").GetInt32()));

        // Elsewhere is still outside, and a punch there still waits for a review.
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var elsewhere = LocationRig.Punch(await geo.PunchAsync("out", (24.990000m, 67.190000m), reason: "On the way"));
        Assert.Equal((true, false), (elsewhere.GetProperty("flagged").GetBoolean(), elsewhere.GetProperty("atFieldDuty").GetBoolean()));

        // The policy's accuracy threshold (50 m) holds there too: a less exact position raises the exception for it and is not called field duty.
        foreach (var (accuracy, exact) in new[] { (60_000m, false), (50.5m, false), (50m, true) })
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(10));
            var judged = await geo.PunchAsync("in", there, reason: "At the customer", accuracy: accuracy);
            Assert.True(judged.Status == HttpStatusCode.Created, judged.Body);
            var said = LocationRig.Punch(judged);
            Assert.Equal((!exact, exact, exact ? null : "accuracy_insufficient", exact ? "outside" : "accuracy_insufficient"),
                (said.GetProperty("flagged").GetBoolean(), said.GetProperty("atFieldDuty").GetBoolean(), said.GetProperty("exceptionKind").GetString(), said.GetProperty("result").GetString()));
            if (!exact)
            {
                await AskedAsync(geo, said);
            }
        }
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Fact]
    public async Task G25_FR_HRM_ATT_39_FR_HRM_ATT_57_a_check_in_away_from_the_field_duty_asks_a_reviewer_however_exact_the_position()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.950000m, 67.150000m);
        var duty = await _h.PostAsync(geo.ManagerUser, "/api/hrm/field-duty-assignments", new { employmentId = geo.Employment, validFrom = ReportOrg.Iso(geo.Org.Today), siteIds = new[] { customer } }, Ct);
        Assert.True(duty.Status == HttpStatusCode.Created, duty.Body);
        foreach (var accuracy in new[] { 10m, 60m, 60_000m }) // about 20 km from the customer
        {
            var punch = await geo.PunchAsync("in", (25.130000m, 67.150000m), reason: "On the way", accuracy: accuracy);
            Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
            var said = LocationRig.Punch(punch);
            Assert.Equal((true, false, "field_duty_outside", "hr"), (said.GetProperty("flagged").GetBoolean(), said.GetProperty("atFieldDuty").GetBoolean(), said.GetProperty("exceptionKind").GetString(), said.GetProperty("review").GetString()));
            await AskedAsync(geo, said);
            _h.Clock.Advance(TimeSpan.FromMinutes(10));
        }
    }

    /// <summary>The review of the check-in runs and a task of it waits for somebody other than the person themselves, not only for an entry in a list.</summary>
    private async Task AskedAsync(LocationRig geo, JsonElement punch)
    {
        var instance = await _h.ScalarAsync<Guid>("select coalesce(workflow_instance_id, '00000000-0000-0000-0000-000000000000') from hrm.attendance_exceptions where id = $1 and status = 'open'", Ct, punch.GetProperty("exceptionId").GetGuid());
        Assert.NotEqual(Guid.Empty, instance);
        var (task, assignee, _) = await geo.TaskAsync(instance);
        Assert.NotEqual(geo.User, assignee);
        var reviewer = assignee == Guid.Empty ? await _h.UserAsync(Ct, null, "hr_admin") : assignee; // the queue of the HR administrators
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reviewer, $"/api/wf/tasks/{task}", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-14")]
    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Fact]
    public async Task G25_R_3813_FR_HRM_ATT_14_FR_HRM_ATT_39_a_place_closed_since_the_request_is_said_to_the_approver_and_opens_nothing()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.930000m, 67.130000m);
        async Task<(Guid Request, Guid Task)> AskAsync(DateOnly day)
        {
            var asked = await _h.PostAsync(geo.User, "/api/hrm/attendance/duty-requests", new { kind = "field_duty", startDate = ReportOrg.Iso(day), endDate = ReportOrg.Iso(day), purpose = "Meter reading", siteId = customer }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            return (asked.Json.GetProperty("id").GetGuid(), await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, asked.Json.GetProperty("instanceId").GetGuid()));
        }

        var coming = await AskAsync(geo.Org.Today.AddDays(1));
        var over = await AskAsync(geo.Org.Today.AddDays(-1));
        await _h.ExecAsync("update hrm.attendance_sites set status = 'inactive' where id = $1", Ct, customer);
        Task<Answer> DecideAsync(Guid task, string how) => _h.PostAsync(geo.ManagerUser, $"/api/wf/tasks/{task}/{how}", new { comment = "Seen", reason = "The place is closed" }, Ct);
        Task<string> StatusAsync(Guid request) => _h.ScalarAsync<string>("select status from hrm.duty_requests where id = $1", Ct, request);

        var refused = await DecideAsync(coming.Task, "approve");
        Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
        Assert.Contains("errors.hrm.attendance.request.place_closed", refused.Body, StringComparison.Ordinal);
        Assert.Equal("submitted", await StatusAsync(coming.Request));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(coming.Task, "reject")).Status); // it still ends
        Assert.Equal("rejected", await StatusAsync(coming.Request));

        // For a day that is over no check-in can come any more: the approval counts the day and enters nothing.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(over.Task, "approve")).Status);
        Assert.Equal("approved", await StatusAsync(over.Request));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.field_duty_assignments where employment_id = $1", geo.Employment));
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task G25_FR_HRM_ATT_39_FR_XM_32_nobody_enters_or_ends_field_duty_for_any_employment_of_their_own()
    {
        var geo = await LocationRig.CreateAsync(_h, LocationRig.Policy("D"));
        var customer = await SiteAsync(geo, 24.940000m, 67.140000m);
        Task<Answer> EnterAsync(Guid user, Guid employment) =>
            _h.PostAsync(user, "/api/hrm/field-duty-assignments", new { employmentId = employment, validFrom = ReportOrg.Iso(geo.Org.Today), siteIds = new[] { customer } }, Ct);

        // A second employment of the manager's own person that reports to the manager.
        var (second, _) = await geo.Org.HireAsync("employee", geo.ManagerEmployment);
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = null, person_id = (select person_id from hrm.employments where id = $2) where id = $1", Ct, second, geo.ManagerEmployment);
        var own = await EnterAsync(geo.ManagerUser, second);
        Assert.Equal((HttpStatusCode.Forbidden, true), (own.Status, own.Body.Contains("errors.hrm.field_duty.own", StringComparison.Ordinal)));

        // Entered by somebody else, it is not ended by the person it is for, however far their right reaches.
        var (ofHr, _) = await geo.Org.HireAsync("employee");
        var duty = await EnterAsync(geo.Org.Hr, ofHr);
        Assert.True(duty.Status == HttpStatusCode.Created, duty.Body);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, ofHr, geo.Org.Hr);
        var ended = await _h.PostAsync(geo.Org.Hr, $"/api/hrm/field-duty-assignments/{duty.Json.GetProperty("id").GetGuid()}/cancel", new { reason = "Not needed" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, true), (ended.Status, ended.Body.Contains("errors.hrm.field_duty.own", StringComparison.Ordinal)));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.field_duty_assignments where id = $1", Ct, duty.Json.GetProperty("id").GetGuid()));
    }

    private async Task<JsonElement> MapAsync(LocationRig geo, string day)
    {
        var map = await _h.GetAsync(geo.Org.Hr, $"{LocationRig.Root}/location-map?companyId={geo.Org.Company}&date={day}", Ct);
        Assert.True(map.Status == HttpStatusCode.OK, map.Body);
        return map.Json;
    }

    private async Task<Guid> SiteAsync(LocationRig geo, decimal lat, decimal lon)
    {
        var location = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Customer"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, location, geo.Org.Company, "CUS" + Guid.NewGuid().ToString("N")[..8], geo.Org.Place.Branch, BaselineSeed.SystemUserId);
        var site = await _h.PostAsync(geo.Org.Hr, LocationRig.Root + "/sites", new { companyId = geo.Org.Company, locationId = location, kind = "customer_premises" }, Ct);
        Assert.True(site.Status == HttpStatusCode.Created, site.Body);
        var id = site.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(geo.Org.Hr, $"{LocationRig.Root}/sites/{id}/fences", new { shape = "circle", center = new { latitude = lat, longitude = lon }, radiusM = 150m }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(geo.Org.Hr, $"{LocationRig.Root}/sites/{id}/activate", new { rowVersion = 1 }, Ct)).Status);
        return id;
    }
}
