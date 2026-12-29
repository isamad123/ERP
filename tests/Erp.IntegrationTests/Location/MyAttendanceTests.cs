using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// The phone's own-attendance reads and the regularization request as a mobile command (slice S1.68a Build items 2, 3 and 5; FR-HRM-MOB-41, MOB-42, ATT-56, ATT-63, ATT-79,
/// OFF-03, OFF-05, OFF-08, FR-XM-26; R-1011, R-1012), through the real API pipeline (device session, S1.61 receipt filter), access engine, workflow and PostgreSQL: one month
/// in one read with shift, flags and requests, only the person's own; one day with its punches and no network address or position; a correction queued on the phone
/// accepted once with its receipt, a repeat answered the first receipt, a second one for the same day refused with its receipt; a locked day flagged and its correction
/// refused (the phone shows the server's refusal), while a punch captured in it is kept for HR without changing the locked result (S1.31, unchanged).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MyAttendanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Month = "/api/hrm/me/attendance/month";
    private const string Regularize = "/api/hrm/attendance/regularization-requests";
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

    private static string MonthOf(DateOnly d) => d.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>A worked day yesterday: the rig's employee rostered 09:00 to 17:00, punched in and out by HR and processed.</summary>
    private async Task<(LocationRig Rig, DateOnly Day, Guid Shift)> WorkedDayAsync()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var day = r.Org.Today.AddDays(-1);
        var shift = await r.Org.ShiftAsync("09:00", "17:00");
        await r.Org.RosterAsync(r.Employment, shift, day);
        await r.Org.PunchAsync(r.Employment, (ReportOrg.At(day, "09:02"), "in"), (ReportOrg.At(day, "17:05"), "out"));
        await r.Org.ProcessAsync(r.Employment, day, day);
        return (r, day, shift);
    }

    /// <summary>A correction request sent from the phone as the app's outbox sends it (Idempotency-Key, capture and device times).</summary>
    private async Task<(Answer Answer, bool Replayed)> PhoneRegularizeAsync(LocationRig r, object body, string key, DateTimeOffset capturedAt)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), r.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, Regularize) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Captured-At", capturedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        var replayed = response.Headers.TryGetValues("Idempotent-Replayed", out var values) && values.Contains("true");
        return (new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct)), replayed);
    }

    private static JsonElement DayOf(Answer month, DateOnly day) =>
        month.Json.GetProperty("days").EnumerateArray().Single(d => d.GetProperty("date").GetString() == ReportOrg.Iso(day));

    private static string[] Flags(JsonElement day) => [.. day.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!)];

    /// <summary>
    /// G22 (A23): the day of the web page "My attendance" after a punch from the phone and an approved correction. Both sources had no text on the page, which then showed nothing but
    /// "Something went wrong". The page is tested with this very answer.
    /// </summary>
    [Fact]
    public async Task G22_FR_HRM_SSP_01_SSP_09_FR_HRM_MOB_40_the_web_day_names_a_phone_punch_and_an_approved_correction()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var punched = await r.PunchAsync("in", LocationRig.Centre);
        Assert.True(punched.Status == HttpStatusCode.Created, punched.Body);
        var at = TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).AddMinutes(-2);
        var asked = await _h.PostAsync(r.User, Regularize, new { workDate = ReportOrg.Iso(r.Org.Today), requestedInTime = at.ToString("HH:mm", CultureInfo.InvariantCulture), reason = "The gate was closed" }, Ct);
        Assert.True((int)asked.Status is >= 200 and < 300, asked.Body);
        var instance = asked.Json.GetProperty("instanceId").GetGuid();
        while (await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance) > 0)
        {
            var (task, assignee, _) = await r.TaskAsync(instance);
            var decided = await _h.PostAsync(assignee == Guid.Empty ? r.Org.Approver : assignee, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        }

        var day = await _h.GetAsync(r.User, "/api/hrm/attendance/my-day", Ct);
        Assert.Equal(HttpStatusCode.OK, day.Status);
        Assert.Equal(["mobile", "regularization"], day.Json.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("source").GetString()!).Order(StringComparer.Ordinal));
        Web.WebAnswers.Same("my-day", day.Json);
    }

    [Trait("Requirement", "FR-HRM-MOB-41")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Fact]
    public async Task FR_HRM_MOB_41_the_month_read_gives_the_persons_own_days_with_shift_and_flags_and_nobody_elses()
    {
        var (r, day, _) = await WorkedDayAsync();
        var month = await _h.GetAsync(r.User, $"{Month}?month={MonthOf(day)}", Ct);
        Assert.True(month.Status == HttpStatusCode.OK, month.Body);
        Assert.Equal(r.Employment, month.Json.GetProperty("employmentId").GetGuid());
        Assert.Equal(3, month.Json.GetProperty("cacheMonths").GetInt32()); // the setting's default
        var worked = DayOf(month, day);
        Assert.Equal("present", worked.GetProperty("result").GetString());
        Assert.StartsWith("Shift ", worked.GetProperty("shift").GetProperty("name").GetProperty("en").GetString(), StringComparison.Ordinal);
        Assert.Equal(ReportOrg.At(day, "09:02"), worked.GetProperty("firstIn").GetDateTimeOffset());
        Assert.Empty(Flags(worked));
        // Every day of the month up to today is listed (an unprocessed day has no result: the phone says "not worked out yet", never "absent").
        var first = new DateOnly(day.Year, day.Month, 1);
        var last = first.AddMonths(1).AddDays(-1) < r.Org.Today ? first.AddMonths(1).AddDays(-1) : r.Org.Today;
        Assert.Equal(last.DayNumber - first.DayNumber + 1, month.Json.GetProperty("days").GetArrayLength());

        // The same read from the phone session gives the same answer (one request per screen).
        using (var phone = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), r.PhoneToken))
        {
            using var answer = await phone.GetAsync($"{Month}?month={MonthOf(day)}", Ct);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        // Only one's own: another person's employment named (even by their manager, who may read the team's days elsewhere) is "not found".
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Month}?employmentId={r.ManagerEmployment}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"{Month}?employmentId={r.Employment}", Ct)).Status);
        // A month that is unreadable or has not started is refused with its key.
        Assert.Contains("errors.hrm.attendance.my.month_invalid", (await _h.GetAsync(r.User, Month + "?month=2026-13", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.attendance.my.month_future", (await _h.GetAsync(r.User, $"{Month}?month={MonthOf(r.Org.Today.AddMonths(1))}", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-MOB-41")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Fact]
    public async Task FR_HRM_MOB_41_the_day_read_lists_the_punches_and_result_without_a_network_address_or_a_position()
    {
        var (r, day, _) = await WorkedDayAsync();
        var answer = await _h.GetAsync(r.User, $"/api/hrm/me/attendance/days/{ReportOrg.Iso(day)}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal("present", answer.Json.GetProperty("day").GetProperty("result").GetString());
        Assert.Equal(2, answer.Json.GetProperty("events").GetArrayLength());
        Assert.False(answer.Json.GetProperty("locked").GetBoolean());

        // Today's phone punch (the notice was acknowledged today): listed with its source and location result, never with the network address or the position.
        var inside = LocationRig.North(20m);
        var punch = await r.PunchAsync("in", inside);
        Assert.True(punch.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, punch.Body);
        var today = await _h.GetAsync(r.User, $"/api/hrm/me/attendance/days/{ReportOrg.Iso(r.Org.Today)}", Ct);
        Assert.True(today.Status == HttpStatusCode.OK, today.Body);
        var only = Assert.Single(today.Json.GetProperty("events").EnumerateArray());
        Assert.Equal("mobile", only.GetProperty("source").GetString());
        Assert.Equal("inside", only.GetProperty("locationResult").GetString());
        Assert.DoesNotContain("ipAddress", today.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(inside.Lat.ToString(CultureInfo.InvariantCulture), today.Body, StringComparison.Ordinal); // the position is only on the access-logged own read
        // Another person's day is "not found".
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"/api/hrm/me/attendance/days/{ReportOrg.Iso(day)}?employmentId={r.Employment}", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-MOB-42")]
    [Trait("Requirement", "FR-HRM-ATT-56")]
    [Trait("Requirement", "FR-HRM-ATT-63")]
    [Trait("Requirement", "FR-HRM-OFF-03")]
    [Fact]
    public async Task FR_HRM_MOB_42_a_correction_queued_on_the_phone_is_accepted_once_with_its_receipt_and_flags_the_day()
    {
        var (r, day, _) = await WorkedDayAsync();
        var missing = day.AddDays(-1); // a day with no punch at all: missing attendance (ATT-63)
        var key = "reg-" + Guid.NewGuid().ToString("N");
        var body = new { workDate = ReportOrg.Iso(missing), requestedInTime = "09:00", requestedOutTime = "17:00", reason = "Forgot my phone at home" };
        var captured = _h.Clock.UtcNow.AddHours(-2); // made two hours ago without a connection
        var (first, firstReplayed) = await PhoneRegularizeAsync(r, body, key, captured);
        Assert.True(first.Status == HttpStatusCode.Accepted, first.Body);
        Assert.False(firstReplayed);
        Assert.Equal("accepted", first.Text("outcome"));
        Assert.Equal("hrm.attendance.regularization", first.Text("command"));
        var id = Guid.Parse(first.Text("resultRef")!);
        Assert.Equal(id, first.Json.GetProperty("request").GetProperty("id").GetGuid());
        Assert.Equal(captured.UtcDateTime, first.Json.GetProperty("capturedAt").GetDateTimeOffset().UtcDateTime, TimeSpan.FromSeconds(1));

        // The lost answer: the same key again gives the first receipt and makes nothing more.
        var (again, replayed) = await PhoneRegularizeAsync(r, body, key, captured);
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        Assert.True(replayed);
        Assert.Equal(id.ToString(), again.Text("resultRef"));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.regularization_requests where employment_id = $1 and work_date = $2", Ct, r.Employment, missing));
        // It never changed the day by itself: it waits for the approval route (the person's manager).
        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.regularization_requests where id = $1", Ct, id));

        var month = await _h.GetAsync(r.User, $"{Month}?month={MonthOf(missing)}", Ct);
        Assert.Contains("request_pending", Flags(DayOf(month, missing)));
        Assert.Contains(month.Json.GetProperty("requests").EnumerateArray(), q => q.GetProperty("id").GetGuid() == id && q.GetProperty("status").GetString() == "submitted");

        // A second correction of the same day under a new key is refused, with its own receipt (the outbox shows it as refused with the reason).
        var (second, _) = await PhoneRegularizeAsync(r, body, "reg-" + Guid.NewGuid().ToString("N"), captured);
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Contains("errors.hrm.attendance.request.already_pending", second.Body, StringComparison.Ordinal);
        Assert.Equal("rejected", second.Json.GetProperty("receipt").GetProperty("outcome").GetString());
    }

    [Trait("Requirement", "FR-HRM-MOB-42")]
    [Trait("Requirement", "FR-HRM-ATT-56")]
    [Fact]
    public async Task FR_HRM_ATT_56_an_explanation_from_the_phone_keeps_the_reason_of_a_field_refusal_and_is_accepted_with_a_time()
    {
        // Review S1.68 M1: the rig's employee punched in only yesterday, so the day has an open "check-out missing" exception the person explains from the phone.
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        var day = r.Org.Today.AddDays(-1);
        await r.Org.RosterAsync(r.Employment, await r.Org.ShiftAsync("09:00", "17:00"), day);
        await r.Org.PunchAsync(r.Employment, (ReportOrg.At(day, "09:00"), "in"));
        await r.Org.ProcessAsync(r.Employment, day, day);
        var exception = await _h.ScalarAsync<Guid>("select id from hrm.attendance_exceptions where employment_id = $1 and work_date = $2 and status = 'open' order by created_at limit 1", Ct, r.Employment, day);

        // Without a time the server refuses; the phone's answer and its receipt carry the field's own reason, not the generic one.
        var (noTime, _) = await PhoneRegularizeAsync(r, new { exceptionId = exception, reason = "Forgot to check out" }, "reg-" + Guid.NewGuid().ToString("N"), _h.Clock.UtcNow.AddMinutes(-1));
        Assert.Equal(HttpStatusCode.BadRequest, noTime.Status);
        Assert.Equal("errors.hrm.attendance.request.times_required", noTime.Text("title"));
        Assert.Equal("errors.hrm.attendance.request.times_required", noTime.Json.GetProperty("receipt").GetProperty("errorCode").GetString());
        // The web's call keeps the generic title with the field errors (unchanged).
        var web = await _h.PostAsync(r.User, Regularize, new { exceptionId = exception, reason = "Forgot to check out" }, Ct);
        Assert.Equal("errors.data.invalid_request", web.Text("title"));

        var (explained, _) = await PhoneRegularizeAsync(r, new { exceptionId = exception, requestedOutTime = "17:10", reason = "Forgot to check out" }, "reg-" + Guid.NewGuid().ToString("N"), _h.Clock.UtcNow.AddMinutes(-1));
        Assert.True(explained.Status == HttpStatusCode.Accepted, explained.Body);
        Assert.Equal(exception, await _h.ScalarAsync<Guid>("select exception_id from hrm.regularization_requests where id = $1", Ct, Guid.Parse(explained.Text("resultRef")!)));
    }

    [Trait("Requirement", "FR-HRM-MOB-45")]
    [Fact]
    public async Task FR_HRM_MOB_45_the_notice_answer_names_the_accuracy_the_persons_policy_asks_for()
    {
        // Review S1.68 M5 (R-1016 as amended): the phone listens until this accuracy; the policy of the rig asks for 50 m.
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false));
        var notice = await _h.GetAsync(r.User, LocationRig.Root + "/location-notice?language=en", Ct);
        Assert.True(notice.Status == HttpStatusCode.OK, notice.Body);
        Assert.Equal(50, notice.Json.GetProperty("accuracyThresholdM").GetInt32());
        await r.SettingAsync("hrm.att.location_enabled", false);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await _h.GetAsync(r.User, LocationRig.Root + "/location-notice?language=en", Ct)).Json.GetProperty("accuracyThresholdM").ValueKind);
    }

    [Trait("Requirement", "FR-HRM-MOB-42")]
    [Trait("Requirement", "FR-XM-26")]
    [Fact]
    public async Task FR_XM_26_a_locked_day_is_flagged_its_phone_correction_is_refused_and_a_late_punch_leaves_the_result()
    {
        var (r, day, _) = await WorkedDayAsync();
        await _h.ExecAsync("update hrm.attendance_periods set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = created_by where pay_group_id = $1", Ct, r.Org.PayGroup);
        var month = await _h.GetAsync(r.User, $"{Month}?month={MonthOf(day)}", Ct);
        Assert.Contains("locked", Flags(DayOf(month, day)));

        var (refused, _) = await PhoneRegularizeAsync(r, new { workDate = ReportOrg.Iso(day), requestedOutTime = "18:00", reason = "Left later" }, "reg-" + Guid.NewGuid().ToString("N"), _h.Clock.UtcNow.AddMinutes(-1));
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.attendance.request.period_locked", refused.Body, StringComparison.Ordinal);
        Assert.Equal("rejected", refused.Json.GetProperty("receipt").GetProperty("outcome").GetString());

        // A punch on a locked day (today: every period of the pay group is locked) is kept (S1.31: a late event for HR's adjustment); processing writes no result for a
        // locked day, and the locked result of yesterday stays as it was.
        var before = await _h.ScalarAsync<string>("select result || '|' || coalesce(last_out::text, '') from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null", Ct, r.Employment, day);
        var late = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.True(late.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, late.Body);
        await r.Org.ProcessAsync(r.Employment, day, r.Org.Today);
        Assert.Equal(before, await _h.ScalarAsync<string>("select result || '|' || coalesce(last_out::text, '') from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null", Ct, r.Employment, day));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_days where employment_id = $1 and work_date = $2", Ct, r.Employment, r.Org.Today));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_events where employment_id = $1 and event_date = $2 and source = 'mobile'", Ct, r.Employment, r.Org.Today));
        var detail = await _h.GetAsync(r.User, $"/api/hrm/me/attendance/days/{ReportOrg.Iso(day)}", Ct);
        Assert.True(detail.Json.GetProperty("locked").GetBoolean());
    }
}
