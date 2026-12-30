#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Attendance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Attendance;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// Phone punches with location through the real API pipeline (device session, S1.61 receipt filter), access engine, workflow and PostgreSQL (slice S1.64b Build items 7
/// to 12; FR-HRM-ATT-36 to -66, -79, OFF-04, OFF-08, PRV-06; FR-XM-05, -26, -32; BR-ATT-A, -B, -C): the spec's acceptance cases (mode A 400 m away refused with the
/// distance; mode B the same punch kept as an exception with the reason and routed; mode C kept with the position; an offline punch of 08:58 received at 11:20 kept with
/// both times), the review returned, answered with a file and approved with the punch and evidence unchanged, nobody deciding their own, a rejected punch leaving the
/// day's result, the notice before the first punch, the switch and the retention that keep no position, and refusals that never carry a position.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LocationCaptureTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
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

    [Trait("Requirement", "FR-HRM-ATT-36")]
    [Trait("Requirement", "FR-HRM-ATT-46")]
    [Trait("Requirement", "FR-HRM-ATT-53")]
    [Fact]
    public async Task FR_HRM_ATT_36_mode_A_refuses_400_m_away_with_the_distance_and_keeps_an_inside_punch_with_sealed_evidence()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false));
        var far = LocationRig.North(400m);
        var refused = await r.PunchAsync("in", far);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.location.outside", refused.Body, StringComparison.Ordinal);
        Assert.InRange(refused.Json.GetProperty("distanceM").GetDecimal(), 299m, 301m);
        Assert.DoesNotContain(far.Lat.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Body, StringComparison.Ordinal); // a refusal never repeats a position
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.attendance_events where employment_id = $1", r.Employment));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where employment_id = $1", r.Employment));
        Assert.Equal(1L, await CountAsync("select count(*) from itg.client_actions where device_id = $1 and outcome = 'rejected'", r.Device)); // the receipt of the refusal

        var inside = await r.PunchAsync("in", LocationRig.North(20m));
        Assert.True(inside.Status == HttpStatusCode.Created, inside.Body);
        Assert.Equal("accepted", inside.Text("outcome"));
        var punch = LocationRig.Punch(inside);
        Assert.Equal("inside", punch.GetProperty("result").GetString());
        Assert.False(punch.GetProperty("flagged").GetBoolean());
        var eventId = LocationRig.EventOf(inside);
        Assert.Equal("mobile|inside|none|False", await _h.ScalarAsync<string>("select source || '|' || location_result || '|' || distance_band || '|' || is_exception::text from hrm.attendance_events where id = $1", Ct, eventId).ContinueWith(t => t.Result.Replace("false", "False", StringComparison.Ordinal), Ct));

        // The evidence is apart from the event: the position sealed (never in clear in the database), its grid cell, the site and boundary judged, the phone, the retention day.
        var row = await _h.ScalarAsync<string>("select row_to_json(v)::text from hrm.location_evidence v where event_id = $1", Ct, eventId);
        using var ev = JsonDocument.Parse(row);
        Assert.Equal("inside", ev.RootElement.GetProperty("result").GetString());
        Assert.Equal("A", ev.RootElement.GetProperty("mode").GetString());
        Assert.Equal(r.Site, ev.RootElement.GetProperty("site_id").GetGuid());
        Assert.Equal(r.Device, ev.RootElement.GetProperty("device_id").GetGuid());
        Assert.Equal("24.861,67.001", ev.RootElement.GetProperty("grid_cell").GetString());
        Assert.Equal(ReportOrg.Iso(r.FirstDay.AddMonths(6)), ev.RootElement.GetProperty("retention_until").GetString());
        Assert.DoesNotContain("24.8608", row, StringComparison.Ordinal);
        Assert.DoesNotContain("67.0011", row, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-37")]
    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Trait("Requirement", "FR-HRM-ATT-59")]
    [Trait("Requirement", "FR-HRM-ATT-60")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task FR_HRM_ATT_37_57_60_BR_ATT_C_mode_B_flags_the_punch_routes_it_and_the_review_returns_and_approves_without_touching_the_punch()
    {
        var r = await LocationRig.CreateAsync(_h);
        Assert.Contains("errors.hrm.location.reason_required", (await r.PunchAsync("in", LocationRig.North(400m))).Body, StringComparison.Ordinal);
        var flagged = await r.PunchAsync("in", LocationRig.North(200m), reason: "Client visit across the road");
        Assert.True(flagged.Status == HttpStatusCode.Created, flagged.Body);
        var punch = LocationRig.Punch(flagged);
        Assert.Equal(("outside", "outside_fence", "supervisor"), (punch.GetProperty("result").GetString(), punch.GetProperty("exceptionKind").GetString(), punch.GetProperty("review").GetString()));
        Assert.InRange(punch.GetProperty("distanceM").GetDecimal(), 99m, 101m);
        var eventId = LocationRig.EventOf(flagged);
        var exceptionId = punch.GetProperty("exceptionId").GetGuid();
        var before = await r.RowsOfAsync(eventId);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, exceptionId);

        // The supervisor is the line manager; the employee never decides their own exception (BR-ATT-C, FR-XM-32).
        var (task, assignee, step) = await r.TaskAsync(instance);
        Assert.Equal((r.ManagerUser, "review"), (assignee, step));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);

        // Returned for correction; the employee adds a file and answers; the supervisor approves.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{task}/return", new { comment = "Attach the visit note" }, Ct)).Status);
        var mine = await _h.GetAsync(r.User, LocationRig.Root + "/my-location-exceptions", Ct);
        Assert.Equal("returned", mine.Json.GetProperty("items")[0].GetProperty("reviewStatus").GetString());
        var file = await UploadAsync(r.User, exceptionId);
        Assert.True(file == HttpStatusCode.Created, "the employee attaches a file to an open exception");
        var answered = await _h.PostAsync(r.User, $"{LocationRig.Root}/location-exceptions/{exceptionId}/resubmit", new { reason = "Visit note attached" }, Ct);
        Assert.True(answered.Status == HttpStatusCode.Accepted, answered.Body);
        var (again, assignee2, _) = await r.TaskAsync(instance);
        Assert.Equal(r.ManagerUser, assignee2);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{again}/approve", new { comment = "Fine" }, Ct)).Status);

        Assert.Equal("accepted|1", await _h.ScalarAsync<string>("select status || '|' || coalesce(array_length(file_ids, 1), 0) from hrm.attendance_exceptions where id = $1", Ct, exceptionId));
        Assert.Equal(before, await r.RowsOfAsync(eventId)); // ATT-60: the punch and its evidence are unchanged
        var history = await _h.ScalarAsync<string>("select string_agg(event, ',' order by created_at, id) from wf.workflow_history where instance_id = $1", Ct, instance);
        Assert.Contains("returned", history, StringComparison.Ordinal);
        Assert.Contains("resubmitted", history, StringComparison.Ordinal);
        Assert.Contains("approved", history, StringComparison.Ordinal);

        // A decided exception never changes (database rule, FR-HRM-ATT-59).
        Assert.Equal("ck_attendance_exceptions_location", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            _h.ExecAsync("update hrm.attendance_exceptions set status = 'rejected' where id = $1", Ct, exceptionId))).ConstraintName);
    }

    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Trait("Requirement", "FR-HRM-ATT-66")]
    [Fact]
    public async Task FR_HRM_ATT_57_66_the_distance_thresholds_send_farther_punches_to_the_manager_above_and_to_HR()
    {
        var r = await LocationRig.CreateAsync(_h);
        var manager = LocationRig.Punch(await r.PunchAsync("in", LocationRig.North(500m), reason: "Supplier"));
        var hr = LocationRig.Punch(await r.PunchAsync("out", LocationRig.North(2000m), reason: "Bank"));
        Assert.Equal("manager", manager.GetProperty("review").GetString());
        Assert.Equal("hr", hr.GetProperty("review").GetString());
        var managerInstance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, manager.GetProperty("exceptionId").GetGuid());
        var hrInstance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, hr.GetProperty("exceptionId").GetGuid());
        Assert.Equal(r.BossUser, (await r.TaskAsync(managerInstance)).Assignee);
        Assert.Equal(Guid.Empty, (await r.TaskAsync(hrInstance)).Assignee); // a task of the HR administrators' role
        Assert.Equal("hr_admin", await _h.ScalarAsync<string>("select r.code from wf.workflow_tasks t join iam.roles r on r.id = t.assignee_role_id where t.instance_id = $1 and t.status = 'pending'", Ct, hrInstance));
    }

    [Trait("Requirement", "FR-HRM-ATT-38")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Trait("Requirement", "FR-HRM-ATT-78")]
    [Fact]
    public async Task FR_HRM_ATT_38_79_mode_C_keeps_any_place_and_the_employee_sees_their_own_position_access_logged()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var far = LocationRig.North(3000m);
        var kept = await r.PunchAsync("in", far);
        Assert.True(kept.Status == HttpStatusCode.Created, kept.Body);
        Assert.Equal("outside", LocationRig.Punch(kept).GetProperty("result").GetString());
        Assert.False(LocationRig.Punch(kept).GetProperty("flagged").GetBoolean());

        var logged = await CountAsync("select count(*) from aud.access_log where actor_user_id = $1", r.User);
        var own = await _h.GetAsync(r.User, LocationRig.Root + "/my-locations", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        var item = own.Json.GetProperty("items")[0];
        Assert.Equal(far.Lat, item.GetProperty("position").GetProperty("latitude").GetDecimal());
        Assert.Equal("outside", item.GetProperty("result").GetString());
        Assert.True(await CountAsync("select count(*) from aud.access_log where actor_user_id = $1", r.User) > logged); // ATT-78: a view of a position is logged

        // Nobody else reads it there: another employee's own list is their own.
        var (_, other) = await r.Org.HireAsync();
        var theirs = await _h.GetAsync(other, LocationRig.Root + "/my-locations", Ct);
        Assert.True(theirs.Status == HttpStatusCode.OK, theirs.Body);
        Assert.Equal(0, theirs.Json.GetProperty("items").GetArrayLength());
    }

    [Trait("Requirement", "FR-HRM-ATT-47")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Fact]
    public async Task FR_HRM_ATT_47_OFF_08_an_offline_punch_of_08_58_received_at_11_20_keeps_both_times_and_is_judged_by_the_server()
    {
        var r = await LocationRig.CreateAsync(_h);
        r.ClockTo(1, "11:20");
        var captured = LocationRig.At(r.FirstDay.AddDays(1), "08:58");
        var offline = await r.PunchAsync("in", LocationRig.North(10m), capturedAt: captured, offline: true);
        Assert.True(offline.Status == HttpStatusCode.Created, offline.Body);
        var eventId = LocationRig.EventOf(offline);
        Assert.Equal(captured.UtcDateTime, (await _h.ScalarAsync<DateTime>("select event_at from hrm.attendance_events where id = $1", Ct, eventId)).ToUniversalTime());
        Assert.Equal(LocationRig.At(r.FirstDay.AddDays(1), "11:20").UtcDateTime, (await _h.ScalarAsync<DateTime>("select received_at from hrm.attendance_events where id = $1", Ct, eventId)).ToUniversalTime());
        Assert.Equal("offline|inside", await _h.ScalarAsync<string>("select network_status || '|' || result from hrm.location_evidence where event_id = $1", Ct, eventId));
        var own = await _h.GetAsync(r.User, LocationRig.Root + "/my-locations", Ct);
        Assert.True(own.Json.GetProperty("items")[0].GetProperty("syncedLater").GetBoolean());

        // A policy without offline capture refuses it (ATT-40, MD-08).
        var strict = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false, offline: false));
        var refused = await strict.PunchAsync("in", LocationRig.North(10m), offline: true);
        Assert.Contains("errors.hrm.location.offline_not_allowed", refused.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-60")]
    [Trait("Requirement", "FR-HRM-ATT-64")]
    [Trait("Requirement", "FR-XM-26")]
    [Fact]
    public async Task FR_HRM_ATT_60_64_a_rejected_punch_leaves_the_day_s_result_and_open_location_exceptions_can_block_the_lock()
    {
        var r = await LocationRig.CreateAsync(_h);
        var day = r.FirstDay.AddDays(1);
        var shift = await r.Org.ShiftAsync("09:00", "18:00");
        await r.Org.RosterAsync(r.Employment, shift, day);
        r.ClockTo(2, "10:00");
        var outside = await r.PunchAsync("in", LocationRig.North(200m), capturedAt: LocationRig.At(day, "09:00"), reason: "Gate closed", offline: true);
        Assert.True(outside.Status == HttpStatusCode.Created, outside.Body);
        var inside = await r.PunchAsync("out", LocationRig.North(10m), capturedAt: LocationRig.At(day, "18:00"), offline: true);
        Assert.True(inside.Status == HttpStatusCode.Created, inside.Body);
        await r.Org.ProcessAsync(r.Employment, day, day);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null and first_in is not null", r.Employment, day));
        var exceptionId = LocationRig.Punch(outside).GetProperty("exceptionId").GetGuid();
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.attendance_exceptions where id = $1 and attendance_day_id is not null", exceptionId)); // attached to its day

        // Open location exceptions block the lock while the company says so (ATT-64).
        await r.SettingAsync("hrm.att.location_exceptions_at_lock", "block");
        var payPeriod = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and $2 between start_date and end_date", Ct, r.Org.PayGroup, day);
        var blocked = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IAttendancePeriodLock>().LockAsync(new PeriodLockRequest(payPeriod, null, true, r.Org.Hr, "test"), null, Ct), fx);
        Assert.Equal((PeriodLockOutcome.Refused, "errors.hrm.attendance.lock.location_exceptions_open"), (blocked.Outcome, blocked.ErrorKey));

        // Whoever the task is with, a sign-in of another employment of the person does not decide it (X3, R-3601).
        var twin = await _h.UserAsync(Ct, null, "hr_admin");
        var (second, _) = await r.Org.HireAsync();
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = $3, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, r.Employment, second, twin);
        var handed = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = (select workflow_instance_id from hrm.attendance_exceptions where id = $1) and status = 'pending'", Ct, exceptionId);
        await _h.ExecAsync("update wf.workflow_tasks set assignee_user_id = $2 where id = $1", Ct, handed, twin);
        foreach (var decision in new[] { "approve", "reject" })
        {
            var own = await _h.PostAsync(twin, $"/api/wf/tasks/{handed}/{decision}", new { comment = "mine" }, Ct);
            Assert.True(own.Status != HttpStatusCode.OK && own.Body.Contains("errors.hrm.location.own_exception", StringComparison.Ordinal), own.Body);
        }

        await _h.ExecAsync("update wf.workflow_tasks set assignee_user_id = $2 where id = $1", Ct, handed, r.ManagerUser);

        // The supervisor rejects: the punch stops counting; the event and its evidence never change (ATT-60).
        var before = await r.RowsOfAsync(LocationRig.EventOf(outside));
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, exceptionId);
        var (task, _, _) = await r.TaskAsync(instance);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{task}/reject", new { comment = "Not at the site" }, Ct)).Status);
        await r.Org.ProcessAsync(r.Employment, day, day);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null and first_in is not null", r.Employment, day));
        Assert.Equal(before, await r.RowsOfAsync(LocationRig.EventOf(outside)));
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.attendance_exceptions where id = $1", Ct, exceptionId));
    }

    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Trait("Requirement", "FR-XM-32")]
    [Trait("Requirement", "FR-HRM-ATT-51")]
    [Fact]
    public async Task FR_HRM_ATT_57_FR_XM_32_S164b_H1_M1_the_employee_cannot_withdraw_the_review_and_HR_decides_one_whose_review_does_not_run()
    {
        var r = await LocationRig.CreateAsync(_h);
        await r.SettingAsync("hrm.att.mobile_sequence_rule", "refuse");
        var flagged = await r.PunchAsync("in", LocationRig.North(200m), reason: "Gate closed");
        Assert.True(flagged.Status == HttpStatusCode.Created, flagged.Body);
        var exceptionId = LocationRig.Punch(flagged).GetProperty("exceptionId").GetGuid();
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, exceptionId);
        var decide = $"{LocationRig.Root}/location-exceptions/{exceptionId}/decide";

        // Review H1: the employee is the requester, but the review of their own flagged punch is not theirs to withdraw; the task stays with the supervisor.
        var withdrawn = await _h.PostAsync(r.User, $"/api/wf/instances/{instance}/withdraw", new { reason = "never mind" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, withdrawn.Status);
        Assert.Contains("errors.hrm.location.review_not_withdrawable", withdrawn.Body, StringComparison.Ordinal);
        var (task, assignee, _) = await r.TaskAsync(instance);
        Assert.Equal(r.ManagerUser, assignee);
        Assert.Equal("open|running", await _h.ScalarAsync<string>(
            "select x.status || '|' || i.status from hrm.attendance_exceptions x join wf.workflow_instances i on i.id = x.workflow_instance_id where x.id = $1", Ct, exceptionId));

        // Review M1: HR decides only an exception whose review does not run (here: returned and not answered); never the employee's own.
        Assert.Contains("errors.hrm.location.review_running", (await _h.PostAsync(r.Org.Approver, decide, new { decision = "reject" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{task}/return", new { comment = "Say which gate" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, decide, new { decision = "accept" }, Ct)).Status);

        // An HR administrator with an employment of the same person decides it no more than the person's own sign-in does (R-3601).
        var staff = await _h.UserAsync(Ct, null, "hr_admin");
        var (other, _) = await r.Org.HireAsync();
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = $3, person_id = (select e.person_id from hrm.employments e join hrm.attendance_exceptions x on x.employment_id = e.id where x.id = $1) where id = $2", Ct, exceptionId, other, staff);
        var theirs = await _h.PostAsync(staff, decide, new { decision = "accept" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, theirs.Status);
        Assert.Contains("errors.hrm.location.own_exception", theirs.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Org.Approver, decide, new { decision = "maybe" }, Ct)).Status);
        var decided = await _h.PostAsync(r.Org.Approver, decide, new { decision = "reject" }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.attendance_exceptions where id = $1", Ct, exceptionId));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.User, $"{LocationRig.Root}/location-exceptions/{exceptionId}/resubmit", new { reason = "late answer" }, Ct)).Status);
        Assert.Contains("errors.hrm.location.exception_not_open", (await _h.PostAsync(r.Org.Approver, decide, new { decision = "accept" }, Ct)).Body, StringComparison.Ordinal);

        // Review L2 (R-883): the rejected check-in no longer sets the order, so the next real check-in (half an hour later, not a duplicate) is accepted.
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var next = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);
    }

    [Trait("Requirement", "FR-HRM-ATT-43")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Fact]
    public async Task FR_HRM_ATT_43_OFF_04_S164b_M2_a_punch_sent_later_is_judged_by_the_notice_in_force_when_it_was_captured()
    {
        var r = await LocationRig.CreateAsync(_h);
        var day = r.FirstDay.AddDays(1);
        r.ClockTo(1, "08:00");
        await r.PublishNoticeAsync("Location notice, new retention"); // version 2, not yet acknowledged
        r.ClockTo(1, "10:00");

        // Captured offline at 07:30 under version 1, which the person had acknowledged: accepted.
        var before = await r.PunchAsync("in", LocationRig.North(10m), capturedAt: LocationRig.At(day, "07:30"), offline: true);
        Assert.True(before.Status == HttpStatusCode.Created, before.Body);

        // Captured at 09:00, after version 2 was published and before it was acknowledged: refused; so is a punch now.
        Assert.Contains("errors.hrm.location.notice_not_acknowledged", (await r.PunchAsync("out", LocationRig.North(10m), capturedAt: LocationRig.At(day, "09:00"), offline: true)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.location.notice_not_acknowledged", (await r.PunchAsync("out", LocationRig.North(10m))).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-47")]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Fact]
    public async Task FR_HRM_ATT_47_OFF_08_S164b_M3_the_server_decides_a_punch_was_sent_later_whatever_the_phone_says()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false, offline: false));
        var lenient = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var day = r.FirstDay.AddDays(1);
        r.ClockTo(1, "12:00");

        // Captured at 09:00 and received at 12:00: offline for the policy, also when the phone says it was online.
        foreach (var said in new[] { true, false })
        {
            var late = await r.PunchAsync("in", LocationRig.North(10m), capturedAt: LocationRig.At(day, "09:00"), offline: said);
            Assert.Equal(HttpStatusCode.BadRequest, late.Status);
            Assert.Contains("errors.hrm.location.offline_not_allowed", late.Body, StringComparison.Ordinal);
        }

        var now = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.True(now.Status == HttpStatusCode.Created, now.Body);
        Assert.Equal("online", await _h.ScalarAsync<string>("select network_status from hrm.location_evidence where event_id = $1", Ct, LocationRig.EventOf(now)));

        // With offline allowed, the punch the phone called online is stored as sent later, with the flag for the reviewer.
        var kept = await lenient.PunchAsync("in", LocationRig.North(10m), capturedAt: LocationRig.At(day, "09:00"), offline: false);
        Assert.True(kept.Status == HttpStatusCode.Created, kept.Body);
        Assert.Equal("offline|true", await _h.ScalarAsync<string>(
            "select network_status || '|' || (risk_flags ->> 'sent_later_said_online') from hrm.location_evidence where event_id = $1", Ct, LocationRig.EventOf(kept)));
    }

    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Trait("Requirement", "FR-HRM-ATT-47")]
    [Fact]
    public async Task FR_HRM_OFF_08_a_punch_after_the_backdating_window_waits_for_HR_and_counts_once_approved()
    {
        var r = await LocationRig.CreateAsync(_h);
        var restore = await _h.PutAsync(r.Admin, "/api/cfg/settings/itg.sync.backdating_action", new { layer = "tenant", value = "review", reason = "location test" }, Ct);
        Assert.True(restore.Status == HttpStatusCode.OK, restore.Body);
        try
        {
            r.ClockTo(4, "10:00"); // 73 hours after the capture: past the 72-hour window, inside the receipts' margin
            var late = await r.PunchAsync("in", LocationRig.North(10m), capturedAt: LocationRig.At(r.FirstDay.AddDays(1), "09:00"), offline: true);
            Assert.True(late.Status == HttpStatusCode.Accepted, late.Body);
            Assert.Equal("in_review", late.Text("outcome"));
            var punch = LocationRig.Punch(late);
            Assert.Equal(("late_sync", "hr", false), (punch.GetProperty("exceptionKind").GetString(), punch.GetProperty("review").GetString(), punch.GetProperty("countsNow").GetBoolean()));
            var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, punch.GetProperty("exceptionId").GetGuid());
            var (task, assignee, _) = await r.TaskAsync(instance);
            Assert.Equal(Guid.Empty, assignee); // HR administrators' role
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "Phone was off" }, Ct)).Status);
            Assert.Equal("accepted", await _h.ScalarAsync<string>("select status from hrm.attendance_exceptions where id = $1", Ct, punch.GetProperty("exceptionId").GetGuid()));
        }
        finally
        {
            await _h.PutAsync(r.Admin, "/api/cfg/settings/itg.sync.backdating_action", new { layer = "tenant", value = "reject", reason = "location test done" }, Ct);
        }
    }

    [Trait("Requirement", "FR-HRM-ATT-43")]
    [Trait("Requirement", "FR-HRM-PRV-06")]
    [Fact]
    public async Task FR_HRM_ATT_43_PRV_06_the_notice_is_acknowledged_before_the_first_punch_and_again_after_a_new_version()
    {
        var r = await LocationRig.CreateAsync(_h, notice: false);
        var none = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.Equal(HttpStatusCode.Conflict, none.Status);
        Assert.Contains("errors.hrm.location.notice_missing", none.Body, StringComparison.Ordinal);

        var version = await r.PublishNoticeAsync("Location notice");
        var unread = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.Contains("errors.hrm.location.notice_not_acknowledged", unread.Body, StringComparison.Ordinal);
        var shown = await _h.GetAsync(r.User, $"{LocationRig.Root}/location-notice?language=ur", Ct);
        Assert.Equal(("ur", false), (shown.Json.GetProperty("notice").GetProperty("language").GetString(), shown.Json.GetProperty("acknowledged").GetBoolean()));
        Assert.True(shown.Json.GetProperty("locationEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.User, LocationRig.Root + "/location-notice/acknowledge", new { versionNo = version, language = "ur" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", LocationRig.North(10m))).Status);

        // A new version (purpose or retention changed) asks again; a published text never changes (database rule).
        var next = await r.PublishNoticeAsync("Location notice, new retention");
        Assert.Contains("errors.hrm.location.notice_not_acknowledged", (await r.PunchAsync("out", LocationRig.North(10m))).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.User, LocationRig.Root + "/location-notice/acknowledge", new { versionNo = version, language = "en" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.User, LocationRig.Root + "/location-notice/acknowledge", new { versionNo = next, language = "en" }, Ct)).Status);
        Assert.Equal("ck_location_notices_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            _h.ExecAsync("update hrm.location_notices set body = 'changed' where company_id = $1 and version_no = $2", Ct, r.Org.Company, version))).ConstraintName);
    }

    [Trait("Requirement", "FR-HRM-ATT-82")]
    [Trait("Requirement", "FR-HRM-ATT-77")]
    [Fact]
    public async Task FR_HRM_ATT_82_77_with_location_off_a_punch_keeps_time_and_device_only_and_without_a_retention_no_position_is_kept()
    {
        var off = await LocationRig.CreateAsync(_h, enabled: false);
        var plain = await off.PunchAsync("in", LocationRig.North(5000m));
        Assert.True(plain.Status == HttpStatusCode.Created, plain.Body);
        Assert.False(LocationRig.Punch(plain).GetProperty("locationChecked").GetBoolean());
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where employment_id = $1", off.Employment));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.attendance_events where employment_id = $1 and source = 'mobile' and location_result is null", off.Employment));
        Assert.Equal(1L, await CountAsync("select count(*) from itg.client_actions where device_id = $1 and outcome = 'accepted'", off.Device)); // the device is on the receipt

        var noRetention = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false), retentionMonths: 0);
        var kept = await noRetention.PunchAsync("in", LocationRig.North(3000m));
        Assert.True(kept.Status == HttpStatusCode.Created, kept.Body);
        Assert.Equal("outside|true|true", await _h.ScalarAsync<string>("select result || '|' || (position is null)::text || '|' || (grid_cell is null)::text from hrm.location_evidence where employment_id = $1", Ct, noRetention.Employment));
    }

    [Trait("Requirement", "FR-HRM-ATT-46")]
    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task FR_HRM_ATT_46_PRV_02_no_position_or_boundary_reaches_a_log_line_at_any_level()
    {
        // A place 250 m north and 0.4 km east written with digits no other test uses; the circle's centre is the boundary.
        var at = (Lat: LocationRig.North(250m).Lat, Lon: LocationRig.Centre.Lon + 0.004321m);
        var strict = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false));
        var flagged = await LocationRig.CreateAsync(_h, LocationRig.Policy("B", reason: false));
        var kept = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var before = LocationLogs.Instance.Lines.Count;

        Assert.Equal(HttpStatusCode.BadRequest, (await strict.PunchAsync("in", at)).Status);
        Assert.Equal(HttpStatusCode.Created, (await flagged.PunchAsync("in", at)).Status); // kept with a flag and an exception under review
        Assert.Equal(HttpStatusCode.Created, (await kept.PunchAsync("in", at)).Status);
        var mine = await _h.GetAsync(kept.User, $"{LocationRig.Root}/my-locations", Ct);
        Assert.Equal(HttpStatusCode.OK, mine.Status);
        Assert.Contains(at.Lat.ToString(CultureInfo.InvariantCulture), mine.Body, StringComparison.Ordinal); // the person sees their own position (ATT-79)

        var lines = LocationLogs.Instance.Lines.ToArray();
        Assert.True(lines.Length > before, "the host logged nothing: the capture is not attached");
        string[] secrets =
        [
            at.Lat.ToString(CultureInfo.InvariantCulture), at.Lon.ToString(CultureInfo.InvariantCulture),
            LocationRig.Centre.Lat.ToString(CultureInfo.InvariantCulture), LocationRig.Centre.Lon.ToString(CultureInfo.InvariantCulture),
            at.Lat.ToString("0.####", CultureInfo.InvariantCulture), at.Lon.ToString("0.####", CultureInfo.InvariantCulture),
        ];
        var found = lines.FirstOrDefault(l => secrets.Any(x => l.Contains(x, StringComparison.Ordinal)));
        Assert.True(found is null, $"a position or a boundary reached the log: {found}");
    }

    [Trait("Requirement", "FR-HRM-ATT-65")]
    [Fact]
    public async Task FR_HRM_ATT_65_a_faked_position_is_refused_where_mode_A_blocks_it_and_flagged_from_the_phone_s_signals_elsewhere()
    {
        var strict = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", "block", reason: false));
        Assert.Contains("errors.hrm.location.mock_blocked", (await strict.PunchAsync("in", LocationRig.North(10m), mock: true)).Body, StringComparison.Ordinal);

        var flag = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false, types: [new { type = "mock_suspected", severity = "high", route = "hr" }]));
        await _h.ExecAsync("update iam.devices set risk_signals = '{\"mock_location_seen\": true}'::jsonb where id = $1", Ct, flag.Device);
        var flagged = LocationRig.Punch(await flag.PunchAsync("in", LocationRig.North(10m)));
        Assert.Equal(("mock_suspected", "mock_suspected", "hr"), (flagged.GetProperty("result").GetString(), flagged.GetProperty("exceptionKind").GetString(), flagged.GetProperty("review").GetString()));
        Assert.Equal("true", await _h.ScalarAsync<string>("select (risk_flags ->> 'mock_seen_on_device') from hrm.location_evidence where employment_id = $1", Ct, flag.Employment));
    }

    [Trait("Requirement", "FR-HRM-ATT-51")]
    [Fact]
    public async Task FR_HRM_ATT_51_the_same_key_records_one_punch_and_the_order_rule_refuses_an_out_before_an_in()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var key = LocationRig.Key();
        var first = await r.PunchAsync("in", LocationRig.North(10m), key: key);
        var again = await r.PunchAsync("in", LocationRig.North(10m), key: key);
        Assert.Equal(first.Text("resultRef"), again.Text("resultRef"));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.attendance_events where employment_id = $1", r.Employment));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_evidence where employment_id = $1", r.Employment));

        var ordered = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        await ordered.SettingAsync("hrm.att.mobile_sequence_rule", "refuse");
        Assert.Contains("errors.hrm.location.sequence", (await ordered.PunchAsync("out", LocationRig.North(10m))).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, (await ordered.PunchAsync("in", LocationRig.North(10m))).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-62")]
    [Trait("Requirement", "FR-HRM-ATT-61")]
    [Fact]
    public async Task FR_HRM_ATT_61_62_reviewers_filter_by_site_and_HR_sees_advisory_indicators_of_repeated_exceptions()
    {
        var r = await LocationRig.CreateAsync(_h);
        await r.PunchAsync("in", LocationRig.North(200m), reason: "one");
        await r.PunchAsync("out", LocationRig.North(220m), reason: "two");
        var queue = await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/exceptions?companyId={r.Org.Company}&siteId={r.Site}", Ct);
        Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
        Assert.Equal(2, queue.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(2, queue.Json.GetProperty("groups").GetProperty("bySite")[0].GetProperty("count").GetInt32());

        var unset = await _h.GetAsync(r.Org.Approver, $"{LocationRig.Root}/location-indicators?companyId={r.Org.Company}", Ct);
        Assert.False(unset.Json.GetProperty("configured").GetBoolean());
        await r.SettingAsync("hrm.att.repeat_exception_threshold", 2);
        await r.SettingAsync("hrm.att.repeat_exception_days", 7);
        var set = await _h.GetAsync(r.Org.Approver, $"{LocationRig.Root}/location-indicators?companyId={r.Org.Company}", Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        Assert.Equal(r.Employment, set.Json.GetProperty("people")[0].GetProperty("employmentId").GetGuid());
        Assert.Equal("hrm.location.indicators.advisory", set.Json.GetProperty("advisory").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.User, $"{LocationRig.Root}/location-indicators?companyId={r.Org.Company}", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-42")]
    [Fact]
    public async Task FR_HRM_ATT_42_the_simulator_counts_what_a_stricter_rule_would_change_without_a_position_or_a_person()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        await r.PunchAsync("in", LocationRig.North(20m));
        await r.PunchAsync("out", LocationRig.North(400m));
        var simulated = await _h.PostAsync(r.Org.Hr, LocationRig.Root + "/location-policy/simulate", new { companyId = r.Org.Company, days = 7, parameters = LocationRig.Policy("A", reason: false) }, Ct);
        Assert.True(simulated.Status == HttpStatusCode.OK, simulated.Body);
        Assert.Equal(2, simulated.Json.GetProperty("punches").GetInt32());
        Assert.Equal(1, simulated.Json.GetProperty("simulated").GetProperty("rejected").GetInt32());
        Assert.Equal(1, simulated.Json.GetProperty("changedOutcomes").GetInt32());
        Assert.DoesNotContain("24.86", simulated.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Employment.ToString(), simulated.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, LocationRig.Root + "/location-policy/simulate", new { companyId = r.Org.Company, days = 7, parameters = LocationRig.Policy("A") }, Ct)).Status);
    }

    private async Task<HttpStatusCode> UploadAsync(Guid user, Guid exception)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(LocationNames.ExceptionOwnerType), "OwnerType" }, { new StringContent(exception.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "visit-note.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        return response.StatusCode;
    }
}
