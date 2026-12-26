#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// A company that records work-time trails (slice S1.81b): the location rig of S1.64b (an employee with a registered phone under a line manager under a second manager), a shift from 08:00 to
/// 17:00 on the ten days after the first, trail rules a second person approved, a published notice, the recorded legal review, the switch turned on by two administrators, and the employee
/// assigned from the earliest day on. The clock stands at 08:00 of that day; the notice is accepted when asked.
/// </summary>
internal sealed class TrailRig
{
    public const string Root = "/api/hrm/trails";
    private readonly AccessHarness _h;

    private TrailRig(AccessHarness h, LocationRig location)
    {
        _h = h;
        Location = location;
    }

    public LocationRig Location { get; }

    public ReportOrg Org => Location.Org;

    /// <summary>A second HR administrator, not an employee.</summary>
    public Guid Second { get; private set; }

    public Guid Shift { get; private set; }

    public Guid Assignment { get; private set; }

    /// <summary>The first day of the assignment.</summary>
    public DateOnly Day { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static async Task<AccessHarness> HarnessAsync(TenancyFixture fx)
    {
        var h = await AccessHarness.ForTenantAsync(fx, "trl", services: LocationLogs.AddTo);
        await LocationRig.LicenseAsync(fx, h.Code);
        return h;
    }

    /// <summary>The company with everything but its trails.</summary>
    public static async Task<TrailRig> BareAsync(AccessHarness h) => await OnAsync(h, await LocationRig.CreateAsync(h, LocationRig.Policy("C", reason: false)));

    /// <summary>The same over a company another suite has made (the offline matrix, S1.81e).</summary>
    public static async Task<TrailRig> OnAsync(AccessHarness h, LocationRig location) => new(h, location) { Second = await h.UserAsync(Ct, null, "hr_admin") };

    public static async Task<TrailRig> CreateAsync(AccessHarness h, bool accept = true, int retentionDays = 30, bool pauses = true, int sampleMinutes = 5, int movementM = 20)
    {
        var rig = await BareAsync(h);
        await rig.RulesAsync(Rules(rig.Org.Company, retentionDays, pauses, sampleMinutes, movementM));
        await rig.NoticeAsync();
        await rig.LegalReviewAsync();
        await rig.SwitchOnAsync();
        rig.Day = await rig.EarliestAsync();
        await rig.RosterAsync(rig.Location.Employment);
        rig.Assignment = (await rig.AssignAsync(rig.Named(rig.Day, null, rig.Location.Employment))).GetProperty("id").GetGuid();
        rig.ClockTo("08:00");
        if (accept)
        {
            await rig.DecideAsync("accepted");
        }

        return rig;
    }

    public static Dictionary<string, object?> Rules(Guid company, int retentionDays = 30, bool pauses = true, int sampleMinutes = 5, int movementM = 20, int? approvalAbove = 2, int basedOn = 0, params Guid[] guarded) => new()
    {
        ["companyId"] = company, ["sampleIntervalMinutes"] = sampleMinutes, ["minMovementM"] = movementM, ["accuracyCeilingM"] = 100, ["maxPointsPerDay"] = 60, ["maxMinutesPerDay"] = 600,
        ["graceMinutes"] = 30, ["retentionDays"] = retentionDays, ["displayDelayMinutes"] = null, ["batteryFloorPercent"] = 15, ["pauseAllowed"] = pauses, ["pausesPerDay"] = pauses ? 2 : null,
        ["pauseMaxMinutes"] = pauses ? 30 : null, ["approvalAbove"] = approvalAbove, ["protectedEmploymentIds"] = guarded, ["reason"] = "TEST rules", ["basedOn"] = basedOn,
    };

    /// <summary>Saves the rules, with a second person where the server asks for one.</summary>
    public async Task RulesAsync(Dictionary<string, object?> rules)
    {
        var saved = await _h.PostAsync(Org.Hr, Root + "/policy", rules, Ct);
        if (saved.Status == HttpStatusCode.Accepted)
        {
            saved = await ApproveAsync(Second, saved.Json.GetProperty("requestId").GetGuid());
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            return;
        }

        Assert.True(saved.Status == HttpStatusCode.Created, saved.Body);
    }

    public Task<Answer> ApproveAsync(Guid user, Guid request) => _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/approve", new { comment = "ok" }, Ct);

    public async Task<int> NoticeAsync()
    {
        var draft = await _h.PostAsync(Org.Hr, Root + "/notices", new
        {
            companyId = Org.Company,
            texts = new[] { new { language = "en", title = "Your way during work", body = "TEST what is recorded, when and for how long." }, new { language = "ur", title = "کام کے دوران آپ کا راستہ", body = "آزمائشی متن" } },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var version = draft.Json.GetProperty("versionNo").GetInt32();
        var published = await _h.PostAsync(Org.Hr, Root + "/notices/publish", new { companyId = Org.Company, versionNo = version }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return version;
    }

    public Task<Answer> SettingAsync(Guid user, string key, object? value) =>
        _h.PutAsync(user, "/api/cfg/settings/" + key, new { layer = "company", scopeId = Org.Company, value, reason = "trail test" }, Ct);

    public async Task LegalReviewAsync()
    {
        foreach (var (key, value) in new[] { ("hrm.trail.legal_review_by", "TEST Counsel"), ("hrm.trail.legal_review_on", Iso(Org.Today)) })
        {
            var set = await SettingAsync(Org.Hr, key, value);
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }
    }

    public async Task SwitchOnAsync()
    {
        var held = await SettingAsync(Location.Admin, "hrm.trail.enabled", true);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var approved = await ApproveAsync(await _h.UserAsync(Ct, null, "tenant_admin"), held.Json.GetProperty("requestId").GetGuid());
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    public async Task SwitchOffAsync()
    {
        var off = await SettingAsync(Org.Hr, "hrm.trail.enabled", false);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
    }

    public async Task<DateOnly> EarliestAsync()
    {
        var list = await _h.GetAsync(Org.Hr, $"{Root}/assignments?companyId={Org.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        return DateOnly.Parse(list.Text("earliest")!, CultureInfo.InvariantCulture);
    }

    public async Task RosterAsync(Guid employment)
    {
        Shift = Shift == Guid.Empty ? await Org.ShiftAsync("08:00", "17:00") : Shift;
        await Org.RosterAsync(employment, Shift, [.. Enumerable.Range(1, 12).Select(Location.FirstDay.AddDays)]);
    }

    public Dictionary<string, object?> Named(DateOnly from, DateOnly? to, params Guid[] employments) => new()
    {
        ["companyId"] = Org.Company, ["targetKind"] = "employees", ["employmentIds"] = employments, ["validFrom"] = Iso(from), ["validTo"] = Iso(to ?? from.AddDays(60)), ["reason"] = "TEST meter readers",
    };

    public async Task<JsonElement> AssignAsync(object assignment)
    {
        var made = await _h.PostAsync(Org.Hr, Root + "/assignments", assignment, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    public async Task DecideAsync(string decision, Guid? user = null, int? version = null)
    {
        var answer = await _h.PostAsync(user ?? Location.User, Root + "/my/decision", new { companyId = Org.Company, versionNo = version ?? 1, language = "en", decision }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
    }

    /// <summary>The instant <paramref name="hhmm"/> of the assignment's day, or of <paramref name="days"/> after it.</summary>
    public DateTimeOffset At(string hhmm, int days = 0) => LocationRig.At(Day.AddDays(days), hhmm);

    public void ClockTo(string hhmm, int days = 0) => Location.ClockTo(Day.DayNumber - Location.FirstDay.DayNumber + days, hhmm);

    /// <summary>A check-in on the phone that opens a session; its id.</summary>
    public async Task<Guid> CheckInAsync()
    {
        var punch = await Location.PunchAsync("in", LocationRig.North(10m));
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        Assert.True(punch.Json.TryGetProperty("trail", out var trail), "no session: " + punch.Body);
        return trail.GetProperty("sessionId").GetGuid();
    }

    /// <summary>A punch of another source, entered by HR (as a reader at the gate reports one later).</summary>
    public Task GatePunchAsync(string direction, DateTimeOffset at) => Org.PunchAsync(Location.Employment, (at, direction));

    /// <summary>A day of approved leave today.</summary>
    public async Task<Guid> LeaveTodayAsync()
    {
        var type = (Guid)(await _h.RowAsync("hrm.leave_types", Org.Company, null, Ct))["id"]!;
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.leave_requests (id, company_id, request_no, employment_id, leave_type_id, start_date, end_date, start_part, end_part, days, file_ids, status, custom, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'TRAIL-' || $1::text, $3, $4, $5, $5, 'full', 'full', 1, '{}', 'approved', '{}'::jsonb, now(), $6, now(), $6)
            """, Ct, id, Org.Company, Location.Employment, type, Org.Today, Org.Hr);
        await _h.ExecAsync("""
            insert into hrm.leave_request_days (id, company_id, leave_request_id, employment_id, leave_date, quantity, is_paid, request_status, day_kind, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, 1, true, 'approved', 'leave', now(), $6, now(), $6)
            """, Ct, Guid.CreateVersion7(), Org.Company, id, Location.Employment, Org.Today, Org.Hr);
        return id;
    }

    /// <summary>A check-in that opens nothing.</summary>
    public async Task CheckInWithoutTrailAsync()
    {
        var punch = await Location.PunchAsync("in", LocationRig.North(10m));
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        Assert.False(punch.Json.TryGetProperty("trail", out _), punch.Body);
    }

    public static object Point(DateTimeOffset at, (decimal Lat, decimal Lon) where, decimal accuracyM = 10m, bool mock = false) => new { at, latitude = where.Lat, longitude = where.Lon, accuracyM, mock };

    /// <summary>The person's own page as a phone reads it.</summary>
    public async Task<JsonElement> MineOnAsync(string token)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token);
        using var response = await client.GetAsync(new Uri(Root + "/my", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct)).Json;
    }

    /// <summary>A batch of the mobile command as the phone sends it.</summary>
    public async Task<Answer> SendAsync(Guid session, object[] points, object[]? gaps = null, string? key = null, string? token = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token ?? Location.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + "/points")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { companyId = Org.Company, sessionId = session, points, gaps = gaps ?? [] }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key ?? LocationRig.Key());
        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>The verdict of an accepted batch: how many were stored and the refusals as "reason=n".</summary>
    public static (int Stored, string Refused) Verdict(Answer answer)
    {
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var trail = answer.Json.GetProperty("trail");
        return (trail.GetProperty("stored").GetInt32(), string.Join(",", trail.GetProperty("refused").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetInt32()}")));
    }

    /// <summary>How a session stands in the database: its reason (or "open"), its end in the company's time, forgotten or not, and the positions kept.</summary>
    public async Task<string> StateAsync(Guid session) => await _h.ScalarAsync<string>("""
        select coalesce(close_reason, 'open') || ' ' || coalesce(to_char(closed_at at time zone 'Asia/Karachi', 'HH24:MI'), '-') || case when forgotten then ' forgotten' else '' end || ' '
            || (select count(*) from hrm.trail_points p where p.session_id = s.id and p.position is not null) || '/' || points_count
        from hrm.trail_sessions s where id = $1
        """, Ct, session);

    /// <summary>Delivers every waiting event through the worker's dispatcher.</summary>
    public async Task DispatchAsync(TenancyFixture fx)
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 50; pass++)
        {
            var outcomes = await dispatcher.DispatchOnceAsync(_h.Code, Ct);
            Assert.All(outcomes, o => Assert.True(o.Error is null, o.Error));
            if (outcomes.Count == 0)
            {
                return;
            }
        }
    }

    public async Task<IReadOnlyList<string>> RunJobAsync(TenancyFixture fx, string job)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync(job, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        var logs = await jobs.LogsAsync(run, Ct);
        Assert.True(await jobs.StatusAsync(run, Ct) == "succeeded", string.Join(" | ", logs));
        return logs;
    }
}
