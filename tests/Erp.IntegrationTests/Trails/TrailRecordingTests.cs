#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// What is recorded and what is not (slice S1.81b, CR-199 Part B; R-1937 to R-1940, R-1944, R-1946): a session begins only at a check-in on the person's own phone while everything is there;
/// every end closes it and clears what lies after it; the phone's points are judged one by one; positions are cleared in time, on erasure and never on legal hold.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "CR-199")]
public sealed class TrailRecordingTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = TrailRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static (decimal Lat, decimal Lon) North(decimal metres) => LocationRig.North(metres);

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<PostgresException> RefusedAsync(string sql, params object[] values) => await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));

    /// <summary>The person leaves and comes again, so the next check-in is a new one.</summary>
    private async Task LeaveAsync(TrailRig r)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        var left = await r.Location.PunchAsync("out", North(10m));
        Assert.True(left.Status == HttpStatusCode.Created, left.Body);
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task CR_199_R_1937_a_session_starts_only_when_switch_licence_assignment_consent_and_a_working_day_are_all_there()
    {
        var r = await TrailRig.CreateAsync(_h, accept: false);
        await r.CheckInWithoutTrailAsync(); // assigned, no answer to the notice
        await LeaveAsync(r);
        await r.DecideAsync("declined");
        await r.CheckInWithoutTrailAsync();
        await LeaveAsync(r);
        await r.DecideAsync("accepted");

        await r.SwitchOffAsync();
        await r.CheckInWithoutTrailAsync();
        await LeaveAsync(r);
        await r.SwitchOnAsync();
        var original = await fx.SetClaimAsync(_h.Code, "features", new JsonArray("platform.base", "hrm.core"), Ct);
        try
        {
            await r.CheckInWithoutTrailAsync();
        }
        finally
        {
            await fx.RestoreClaimsAsync(_h.Code, original, CancellationToken.None);
        }

        await LeaveAsync(r);

        // Everything there: the session ends at the latest at the shift's end plus the company's 30 minutes. A second check-in on the phone goes on with it.
        var session = await r.CheckInAsync();
        Assert.Equal(r.At("17:30").UtcDateTime, await _h.ScalarAsync<DateTime>("select must_close_at from hrm.trail_sessions where id = $1", Ct, session));
        Assert.Equal("shift_end", await _h.ScalarAsync<string>("select must_close_reason from hrm.trail_sessions where id = $1", Ct, session));
        var mine = await _h.GetAsync(r.Location.User, $"{Root}/my", Ct);
        Assert.Equal(session, mine.Json.GetProperty("session").GetProperty("sessionId").GetGuid());

        // S1.81e, R-2270: the server's own time, and whether the phone that asks is the one the session belongs to (a browser and the person's other phone are not).
        Assert.Equal(_h.Clock.UtcNow, mine.Json.GetProperty("asOf").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.False(mine.Json.GetProperty("session").GetProperty("thisPhone").GetBoolean());
        Assert.True((await r.MineOnAsync(r.Location.PhoneToken)).GetProperty("session").GetProperty("thisPhone").GetBoolean());
        Assert.False((await r.MineOnAsync((await r.Location.AnotherPhoneAsync()).Token)).GetProperty("session").GetProperty("thisPhone").GetBoolean());
        await LeaveAsync(r);

        // Approved leave today: an ordinary punch and nothing else. An ended assignment: the same.
        var leave = await r.LeaveTodayAsync();
        await r.CheckInWithoutTrailAsync();
        await LeaveAsync(r);
        await _h.ExecAsync("update hrm.leave_requests set status = 'cancelled' where id = $1", Ct, leave);
        await r.CheckInAsync();
        await LeaveAsync(r);
        var ended = await _h.PostAsync(r.Org.Hr, $"{Root}/assignments/{r.Assignment}/end", new { rowVersion = 1 }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        await r.CheckInWithoutTrailAsync();
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.trail_sessions where employment_id = $1", r.Location.Employment));
    }

    [Trait("Requirement", "FR-KRN-SYN-08")]
    [Fact]
    public async Task CR_199_R_1938_R_1939_every_point_is_judged_refusals_are_counted_and_a_repeated_batch_stores_nothing_twice()
    {
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("10:00");
        object[] points =
        [
            TrailRig.Point(r.At("07:59"), North(20m)), // before the check-in
            TrailRig.Point(r.At("08:10"), North(50m)),
            TrailRig.Point(r.At("08:12"), North(150m)), // two minutes later: too soon
            TrailRig.Point(r.At("08:20"), North(55m)), // five metres: not moved
            TrailRig.Point(r.At("08:30"), North(250m), accuracyM: 400m), // not exact enough
            TrailRig.Point(r.At("08:40"), North(350m), mock: true), // kept, with its flag
            TrailRig.Point(r.At("09:10"), North(450m)), // inside the pause
            TrailRig.Point(r.At("09:30"), North(550m)),
            TrailRig.Point(r.At("10:30"), North(650m)), // to come
        ];
        object[] gaps =
        [
            new { kind = "pause", from = r.At("09:00"), to = r.At("09:20") },
            new { kind = "pause", from = r.At("09:32"), to = r.At("09:33") },
            new { kind = "pause", from = r.At("09:35"), to = r.At("09:36") }, // the third of two allowed: kept as a gap, not as a pause
            new { kind = "battery", from = r.At("09:40"), to = r.At("09:50") },
        ];
        var key = LocationRig.Key();
        var first = await r.SendAsync(session, points, gaps, key);
        Assert.Equal((3, "accuracy=1,future=1,not_moved=1,outside_session=1,pause=1,pause_not_allowed=1,too_soon=1"), TrailRig.Verdict(first));
        Assert.Equal("open - 3/3", await r.StateAsync(session));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and mock_reported", session));
        Assert.Equal("app_stopped,battery,pause,pause", await _h.ScalarAsync<string>("select string_agg(kind, ',' order by kind) from hrm.trail_gaps where session_id = $1", Ct, session));

        // The same request again is answered from its receipt; the same points under another key are duplicates.
        var replay = await r.SendAsync(session, points, gaps, key);
        Assert.Equal(first.Status, replay.Status);
        Assert.Equal("open - 3/3", await r.StateAsync(session));
        var again = TrailRig.Verdict(await r.SendAsync(session, [points[1], points[5], points[7]], gaps));
        Assert.Equal((0, "duplicate=3"), again);
        Assert.Equal(4L, await CountAsync("select count(*) from hrm.trail_gaps where session_id = $1", session));

        // A break on the attendance clears what it covers and refuses what comes later for it.
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:55"), North(750m))])).Stored);
        r.ClockTo("10:20");
        foreach (var (direction, at) in new[] { ("break_out", "09:52"), ("break_in", "10:05") })
        {
            await r.GatePunchAsync(direction, r.At(at));
        }

        Assert.Equal("open - 3/3", await r.StateAsync(session));
        Assert.Equal((0, "break=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("10:01"), North(850m))])));

        // Nothing but the person's own phone and session: another phone, no phone, no key, a stranger's session, a batch too large.
        Assert.Contains("errors.hrm.trail.phone_only", (await _h.PostAsync(r.Location.User, Root + "/points", new { sessionId = session, points = new[] { points[1] } }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.trail.session_unknown", (await r.SendAsync(Guid.NewGuid(), [points[1]])).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.trail.batch_invalid", (await r.SendAsync(session, [new { at = r.At("10:10"), latitude = 95, longitude = 10, accuracyM = 5 }])).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.trail.batch_too_large", (await r.SendAsync(session, [.. Enumerable.Range(0, 501).Select(i => TrailRig.Point(r.At("10:10").AddSeconds(i), North(i)))])).Body, StringComparison.Ordinal);

        // The company switches off, or the person withdraws: the whole batch is refused and counted, also what the phone still held.
        await r.SwitchOffAsync();
        var off = await r.SendAsync(session, [TrailRig.Point(r.At("10:15"), North(950m))]);
        Assert.True(off.Status == HttpStatusCode.Conflict, off.Body);
        Assert.Contains("errors.hrm.trail.off", off.Body, StringComparison.Ordinal);
        await r.SwitchOnAsync();
        await r.DecideAsync("withdrawn");
        Assert.Contains("errors.hrm.trail.no_consent", (await r.SendAsync(session, [TrailRig.Point(r.At("10:15"), North(950m))])).Body, StringComparison.Ordinal);
        Assert.Equal("consent_withdrawn 10:20 3/3", await r.StateAsync(session));

        // The database itself refuses a point outside a session, a changed point, a session's end moved later or a deleted session.
        Assert.Equal("ck_trail_points_rules", (await RefusedAsync("""
            insert into hrm.trail_points (id, company_id, session_id, employment_id, session_date, captured_at, received_at, position, accuracy_m, mock_reported, device_risk, retention_until, created_at, created_by)
            select gen_random_uuid(), company_id, id, employment_id, session_date, must_close_at + interval '1 minute', now(), '\x01', 1, false, false, session_date + 30, now(), created_by from hrm.trail_sessions where id = $1
            """, session)).ConstraintName);
        Assert.Equal("ER001", (await RefusedAsync("update hrm.trail_points set accuracy_m = 1 where session_id = $1", session)).SqlState);
        Assert.Equal("ck_trail_sessions_rules", (await RefusedAsync("update hrm.trail_sessions set closed_at = closed_at + interval '1 hour' where id = $1", session)).ConstraintName);
        Assert.Equal("ck_trail_sessions_rules", (await RefusedAsync("delete from hrm.trail_sessions where id = $1", session)).ConstraintName);
    }

    [Trait("Requirement", "FR-HRM-MOB-28")]
    [Fact]
    public async Task CR_199_R_1937_R_1946_check_out_assignment_end_permission_sign_out_and_a_blocked_or_wiped_phone_end_the_session_and_clear_what_follows()
    {
        // A check-out learnt of late (a reader at the gate): the session ends there and the points after it lose their position.
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("11:00");
        Assert.Equal(3, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), North(50m)), TrailRig.Point(r.At("10:00"), North(150m)), TrailRig.Point(r.At("10:50"), North(250m))])).Stored);
        await r.GatePunchAsync("out", r.At("10:30"));
        Assert.Equal("check_out 10:30 2/2", await r.StateAsync(session));
        Assert.Equal((0, "outside_session=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("10:40"), North(350m))])));

        // The phone lost its permission: over from that instant.
        r.ClockTo("11:10");
        session = await r.CheckInAsync();
        r.ClockTo("11:40");
        var lost = await r.SendAsync(session, [TrailRig.Point(r.At("11:20"), North(50m)), TrailRig.Point(r.At("11:35"), North(150m))], [new { kind = "permission_off", from = r.At("11:30"), to = r.At("11:38") }]);
        Assert.Equal((1, "outside_session=1"), TrailRig.Verdict(lost));
        Assert.Equal("permission_removed 11:30 1/1", await r.StateAsync(session));
        await LeaveAsync(r);

        // The assignment ends: at once, for whoever no other assignment covers.
        session = await r.CheckInAsync();
        r.ClockTo("12:00");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"{Root}/assignments/{r.Assignment}/end", new { rowVersion = 1 }, Ct)).Status);
        Assert.Equal("assignment_ended 12:00 0/0", await r.StateAsync(session));

        // The phone's own sign-out, through the kernel's event.
        r = await TrailRig.CreateAsync(_h);
        session = await r.CheckInAsync();
        r.ClockTo("09:00");
        await r.DispatchAsync(fx); // a browser's sign-in ending means nothing to a trail
        Assert.Equal("open - 0/0", await r.StateAsync(session));
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), r.Location.PhoneToken))
        {
            using var gone = await client.PostAsync(new Uri("/api/iam/auth/sign-out", UriKind.Relative), null, Ct);
            Assert.True(gone.IsSuccessStatusCode, gone.StatusCode.ToString());
        }

        await r.DispatchAsync(fx);
        Assert.Equal("sign_out 09:00 0/0", await r.StateAsync(session));

        // A blocked phone, and one revoked with its wipe.
        foreach (var action in new[] { "block", "revoke" })
        {
            r = await TrailRig.CreateAsync(_h);
            session = await r.CheckInAsync();
            r.ClockTo("09:30");
            Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), North(50m))])).Stored);
            var done = await _h.PostAsync(r.Location.Admin, $"/api/iam/devices/{r.Location.Device}/{action}", new { reason = "lost" }, Ct);
            Assert.True(done.Status == HttpStatusCode.NoContent, done.Body);
            r.ClockTo("09:45"); // the event is handled later; the end is when it happened
            await r.DispatchAsync(fx);
            Assert.Equal("device_ended 09:30 1/1", await r.StateAsync(session));
        }
    }

    [Fact]
    public async Task CR_199_R_1937_a_forgotten_session_ends_at_the_shift_s_end_plus_the_grace_and_the_daily_job_flags_it()
    {
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("20:00");
        Assert.Equal((1, "outside_session=1"), TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("17:20"), North(50m)), TrailRig.Point(r.At("17:40"), North(150m))])));
        await r.RunJobAsync(fx, "hrm.trail_sessions_close");
        Assert.Equal("shift_end 17:30 forgotten 1/1", await r.StateAsync(session));
        await r.RunJobAsync(fx, "hrm.trail_sessions_close"); // nothing more to do
        Assert.Equal("shift_end 17:30 forgotten 1/1", await r.StateAsync(session));
    }

    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Trait("Requirement", "FR-HRM-GHR-05")]
    [Trait("Requirement", "FR-KRN-DOC-12")]
    [Fact]
    public async Task CR_199_R_1911_R_1940_R_1944_positions_are_cleared_in_time_kept_on_legal_hold_copied_for_the_person_and_erased()
    {
        var r = await TrailRig.CreateAsync(_h, retentionDays: 60);
        var session = await r.CheckInAsync();
        r.ClockTo("10:00");
        Assert.Equal(2, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), North(50m)), TrailRig.Point(r.At("09:30"), North(150m))])).Stored);

        // The person's copy holds their own positions; the erasure of the category clears them and nothing else.
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Location.Employment);
        var subject = new PersonalDataSubject(person, [r.Location.Employment], [r.Location.User], r.Org.Hr);
        Task<T> Hrm<T>(Func<IPersonalDataSource, Task<T>> act) => r.Location.InCustomerScopeAsync(sp => act(sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm")), fx);
        var copy = (await Hrm(s => s.ExportAsync(subject, Ct))).Tables.Single(t => t.Table == "hrm.trail_points");
        Assert.Equal("trails", copy.Category);
        Assert.Contains(copy.Rows, row => row["position"]!.GetValue<string>().Contains(North(50m).Lat.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

        // The company keeps less from now on: what is older goes at the next purge, except of a person on legal hold.
        Assert.Contains("0 position(s) cleared", string.Join("|", await r.RunJobAsync(fx, "hrm.trail_purge")), StringComparison.Ordinal);
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 1, basedOn: 1));
        r.ClockTo("10:00", days: 3);
        var hold = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.employments', $3, 'TEST dispute.pdf', 'application/pdf', 10, 'x', 'tenants/x/files/held', 1, true, 'clean', true, 'TEST dispute', 1, now(), $4, now(), $4, 1)
            """, Ct, hold, r.Org.Company, r.Location.Employment, BaselineSeed.SystemUserId);
        Assert.Contains("1 person(s) kept on legal hold", string.Join("|", await r.RunJobAsync(fx, "hrm.trail_purge")), StringComparison.Ordinal);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and position is not null", session));
        await _h.ExecAsync("update doc.files set legal_hold = false where id = $1", Ct, hold);
        await _h.ExecAsync("update hrm.trail_points set position = null, purged_at = now(), purge_reason = 'erasure' where session_id = $1 and captured_at = $2", Ct, session, r.At("09:30").ToUniversalTime());
        await r.RunJobAsync(fx, "hrm.trail_purge");
        Assert.Equal("erasure,retention_shortened", await _h.ScalarAsync<string>("select string_agg(purge_reason, ',' order by purge_reason) from hrm.trail_points where session_id = $1 and position is null", Ct, session));

        // The database: never cleared for retention before its day, never filled again.
        Assert.Equal("ck_trail_points_rules", (await RefusedAsync("update hrm.trail_points set purge_reason = 'erasure' where session_id = $1 and purge_reason = 'retention_shortened'", session)).ConstraintName);

        // An erasure clears what is left.
        r = await TrailRig.CreateAsync(_h);
        session = await r.CheckInAsync();
        r.ClockTo("10:00");
        await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), North(50m))]);
        person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Location.Employment);
        subject = new PersonalDataSubject(person, [r.Location.Employment], [r.Location.User], r.Org.Hr);
        var erased = await r.Location.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").EraseAsync(subject, ["trails"], "TEST erasure", Ct), fx);
        Assert.Equal(1, erased.Single(e => e.Category == "trails").Anonymised);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and position is null and purge_reason = 'erasure'", session));
        Assert.DoesNotContain(await r.Location.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").HoldingsAsync(subject, Ct), fx), h => h.Category == "trails");
    }

    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task CR_199_PRV_02_no_position_of_a_trail_reaches_a_log_line_an_event_a_receipt_the_change_log_or_a_refusal()
    {
        // Digits no other test uses.
        (decimal Lat, decimal Lon) one = (North(1237m).Lat, LocationRig.Centre.Lon + 0.013579m), two = (North(1773m).Lat, LocationRig.Centre.Lon + 0.024683m);
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("10:00");
        var before = LocationLogs.Instance.Lines.Count;
        var sent = await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), one), TrailRig.Point(r.At("09:30"), two), TrailRig.Point(r.At("09:31"), one)]);
        Assert.Equal((2, "too_soon=1"), TrailRig.Verdict(sent));
        var refused = await r.SendAsync(session, [new { at = r.At("09:40"), latitude = one.Lat, longitude = two.Lon, accuracyM = -5 }]);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        var mine = await _h.GetAsync(r.Location.User, $"{Root}/my/day?date={TrailRig.Iso(r.Day)}", Ct);
        Assert.Contains(Num(one.Lat), mine.Body, StringComparison.Ordinal);
        r.ClockTo("18:00");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Location.ManagerUser, $"{Root}/team?employmentId={r.Location.Employment}&from={TrailRig.Iso(r.Day)}", Ct)).Status);
        await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct);
        Assert.Contains(Num(one.Lat), (await _h.GetAsync(r.Second, $"{Root}/person?employmentId={r.Location.Employment}&date={TrailRig.Iso(r.Day)}&purpose=TEST", Ct)).Body, StringComparison.Ordinal);
        await r.RunJobAsync(fx, "hrm.trail_sessions_close");

        var lines = LocationLogs.Instance.Lines.ToArray();
        Assert.True(lines.Length > before, "the host logged nothing: the capture is not attached");
        foreach (var secret in new[] { one.Lat, one.Lon, two.Lat, two.Lon }.SelectMany(d => new[] { Num(d), d.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) }))
        {
            Assert.DoesNotContain(lines, l => l.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, sent.Body + refused.Body, StringComparison.Ordinal);
            foreach (var table in new[] { "hrm.outbox_messages", "iam.outbox_messages", "aud.change_log", "aud.access_log", "itg.client_actions", "hrm.trail_points", "hrm.trail_sessions", "hrm.trail_gaps", "job.run_logs" })
            {
                Assert.True(await CountAsync($"select count(*) from {table} t where row_to_json(t)::text like '%' || $1 || '%'", secret) == 0, $"{table} holds {secret}");
            }
        }
    }

    private static string Num(decimal d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
