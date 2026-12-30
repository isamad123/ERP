#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.Hrm.Infrastructure.Trails;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// The findings of the fresh review of S1.81b (<c>docs/reviews/S1.81b-review.md</c>) and the product owner's ruling on H1 (R-1949, R-2150 to R-2155): what is captured while the company does not
/// record is never stored; each supervisory role sees what the company's rules say and nothing else; covered people decide nothing about their own assignment; the second person reads what they
/// approve; nothing is kept or shown past its last day.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "CR-199")]
public sealed class TrailReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = TrailRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => TrailRig.Iso(d);

    private static (decimal Lat, decimal Lon) North(decimal metres) => LocationRig.North(metres);

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private static object[] Points(TrailRig r, params string[] times) => [.. times.Select((t, i) => TrailRig.Point(r.At(t), North(100m * (i + 1))))];

    private static void Says(Answer answer, HttpStatusCode status, string key)
    {
        Assert.True(answer.Status == status, answer.Body);
        Assert.Contains(key, answer.Body, StringComparison.Ordinal);
    }

    /// <summary>What the second person reads on the approval page about one request.</summary>
    private async Task<JsonElement> ReadsAsync(Guid user, Guid request)
    {
        var inbox = await _h.GetAsync(user, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.True(inbox.Status == HttpStatusCode.OK, inbox.Body);
        return inbox.Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request).GetProperty("details");
    }

    private static JsonElement Detail(JsonElement details, string label) => details.EnumerateArray().Single(d => d.GetProperty("label").GetString() == label);

    private Task<Answer> TeamAsync(TrailRig r, Guid user, DateOnly from, DateOnly? to = null) =>
        _h.GetAsync(user, $"{Root}/team?employmentId={r.Location.Employment}&from={Iso(from)}&to={Iso(to ?? from)}", Ct);

    private static List<JsonElement> Sessions(Answer a)
    {
        Assert.True(a.Status == HttpStatusCode.OK, a.Body);
        return [.. a.Json.GetProperty("sessions").EnumerateArray()];
    }

    private async Task<string> CodeAsync(Guid role) => await _h.ScalarAsync<string>("select code from iam.roles where id = $1", Ct, role);

    private static async Task OutAsync(TrailRig r)
    {
        var left = await r.Location.PunchAsync("out", North(10m));
        Assert.True(left.Status == HttpStatusCode.Created, left.Body);
    }

    [Fact]
    public async Task CR_199_R_2150_nothing_captured_while_the_company_did_not_record_or_the_notice_was_not_current_is_ever_stored()
    {
        // P02: off at 09:00, on again at 11:00, the phone sends at 11:30 what it held all along.
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("09:00");
        await r.SwitchOffAsync();
        r.ClockTo("10:00");
        var mine = (await _h.GetAsync(r.Location.User, $"{Root}/my", Ct)).Json;
        Assert.Equal(("off", JsonValueKind.Null), (mine.GetProperty("why").GetString(), mine.GetProperty("session").ValueKind)); // no page says that recording runs
        r.ClockTo("11:00");
        await r.SwitchOnAsync();
        r.ClockTo("11:30");
        Assert.Equal((2, "off=2"), TrailRig.Verdict(await r.SendAsync(session, Points(r, "08:30", "09:30", "10:30", "11:10"))));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and captured_at >= $2 and captured_at < $3", session, r.At("09:00").ToUniversalTime(), r.At("11:00").ToUniversalTime()));

        // Q01: wider rules at 09:00, the new notice at 11:00, accepted at 11:05.
        r = await TrailRig.CreateAsync(_h);
        session = await r.CheckInAsync();
        r.ClockTo("09:00");
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 40, basedOn: 1));
        r.ClockTo("11:00");
        Assert.Equal(2, await r.NoticeAsync());
        r.ClockTo("11:05");
        await r.DecideAsync("accepted", version: 2);
        r.ClockTo("11:30");
        Assert.Equal((2, "not_allowed=3"), TrailRig.Verdict(await r.SendAsync(session, Points(r, "08:30", "09:30", "10:30", "11:02", "11:10"))));

        // P08: a check-in made while it was off opens nothing when it arrives later; one made after does.
        r = await TrailRig.CreateAsync(_h);
        r.ClockTo("08:30");
        await r.SwitchOffAsync();
        r.ClockTo("09:30");
        await r.SwitchOnAsync();
        r.ClockTo("10:00");
        var late = await r.Location.PunchAsync("in", North(10m), r.At("09:00"), offline: true);
        Assert.True(late.Status == HttpStatusCode.Created, late.Body);
        Assert.False(late.Json.TryGetProperty("trail", out _), late.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.trail_sessions where employment_id = $1", r.Location.Employment));
        await OutAsync(r);
        r.ClockTo("10:20");
        Assert.True((await r.Location.PunchAsync("in", North(10m), r.At("10:05"), offline: true)).Json.TryGetProperty("trail", out _));
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1949_each_role_sees_exactly_what_the_rules_give_it_more_asks_again_and_waits_and_less_counts_at_once()
    {
        // The first day is recorded under the start: the direct manager sees everything, nobody else anything.
        var r = await TrailRig.CreateAsync(_h);
        var (manager, boss) = (r.Location.ManagerUser, r.Location.BossUser);
        var role = await _h.RoleAsync(Ct, ["hrm.trails.read_team"], [("*", "all")]);
        var area = await CodeAsync(role);
        await _h.AssignAsync(boss, role, null, _h.Today.AddDays(-1), null, Ct);
        await r.CheckInAsync();
        r.ClockTo("11:00");
        Assert.Equal(3, TrailRig.Verdict(await r.SendAsync((await _h.ScalarAsync<Guid>("select id from hrm.trail_sessions where employment_id = $1", Ct, r.Location.Employment)), Points(r, "09:00", "09:30", "10:00"))).Stored);
        await OutAsync(r);
        r.ClockTo("12:00");
        var full = Sessions(await TeamAsync(r, manager, r.Day)).Single();
        Assert.Equal(["closedAt", "date", "gaps", "line", "openedAt", "places", "sessionId"], full.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal([r.At("09:00"), r.At("09:30"), r.At("10:00")], full.GetProperty("places").EnumerateArray().Select(p => p.GetProperty("at").GetDateTimeOffset()));
        Assert.Equal(HttpStatusCode.NotFound, (await TeamAsync(r, boss, r.Day)).Status); // line manager two levels up, and a role with the permission but no line
        Assert.Equal(0, (await _h.GetAsync(boss, $"{Root}/people?companyId={r.Org.Company}&date={Iso(r.Day)}", Ct)).Json.GetProperty("total").GetInt32());

        // Lines that make no sense, a role that is not there, and roles that never see a trail, also under another name.
        object[] Lines(params (string Role, string Reach, bool Periods, bool Route, bool Times)[] lines) => [.. lines.Select(l => new { role = l.Role, reach = l.Reach, periods = l.Periods, route = l.Route, times = l.Times })];
        Task<Answer> Save(object[]? viewers, int basedOn)
        {
            var rules = TrailRig.Rules(r.Org.Company, basedOn: basedOn);
            rules["viewers"] = viewers;
            return _h.PostAsync(r.Org.Hr, Root + "/policy", rules, Ct);
        }

        var copy = await _h.RoleAsync(Ct, ["hrm.trails.read_team"], [("*", "all")]);
        await _h.ExecAsync("update iam.roles set baseline_code = 'auditor' where id = $1", Ct, copy);
        Says(await Save(Lines((area, "below", false, false, true)), 1), HttpStatusCode.BadRequest, "errors.hrm.trail.viewers.times_need_route");
        Says(await Save(Lines(("nobody_has_this", "direct", true, false, false)), 1), HttpStatusCode.BadRequest, "errors.hrm.trail.viewers.role_unknown");
        Says(await Save(Lines(("zzz_not_there", "direct", true, false, false), ("line_manager", "direct", true, false, false)), 1), HttpStatusCode.BadRequest, "viewers[0]"); // the line as written, not as sorted
        foreach (var never in new[] { "executive", "payroll_manager", "finance_approver", "auditor", await CodeAsync(copy) })
        {
            Says(await Save(Lines((never, "direct", true, false, false)), 1), HttpStatusCode.BadRequest, "errors.hrm.trail.viewers.role_barred");
        }

        // The area role gets the route of everybody below, the manager loses the places: more for one role waits for a second person, who reads it in words.
        var held = await Save(Lines(("line_manager", "direct", true, false, false), (area, "below", false, true, false)), 1);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        var reads = await ReadsAsync(r.Second, request);
        Assert.Equal("Every manager above you with the role Test role can see your route of the day, without times.", Detail(reads, "hrm.trail.detail.sees_more").GetProperty("names").GetProperty("en").GetString());
        Assert.Contains("Line Manager", Detail(reads, "hrm.trail.detail.sees").GetProperty("names").GetProperty("en").GetString(), StringComparison.Ordinal);
        Assert.Single(Sessions(await TeamAsync(r, manager, r.Day)).Single().GetProperty("line").EnumerateArray()); // not in force yet
        Assert.Equal(HttpStatusCode.OK, (await r.ApproveAsync(r.Second, request)).Status);

        // Less counts at once, also for the days before; more never reaches back to them.
        var less = Sessions(await TeamAsync(r, manager, r.Day)).Single();
        Assert.Equal(["closedAt", "date", "gaps", "openedAt", "sessionId"], less.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Empty(Sessions(await TeamAsync(r, boss, r.Day)));

        // Everybody is asked again, by a notice that names who sees what in both languages; the text the company wrote cannot leave it out.
        Assert.Equal("off", (await _h.GetAsync(r.Location.User, $"{Root}/my", Ct)).Text("why"));
        r.ClockTo("13:00");
        Assert.Equal(2, await r.NoticeAsync());
        var mine = (await _h.GetAsync(r.Location.User, $"{Root}/my?language=ur", Ct)).Json;
        var whoSees = mine.GetProperty("notice").GetProperty("whoSees");
        Assert.Contains("Every manager above you with the role Test role can see your route of the day, without times.", whoSees.GetProperty("en").GetString(), StringComparison.Ordinal);
        Assert.Contains("آپ سے اوپر ہر مینیجر", whoSees.GetProperty("ur").GetString(), StringComparison.Ordinal);
        Assert.Contains("ایچ آر", whoSees.GetProperty("ur").GetString(), StringComparison.Ordinal);
        Assert.Equal([area, "line_manager"], mine.GetProperty("viewers").EnumerateArray().Select(v => v.GetProperty("role").GetString()).Order(StringComparer.Ordinal).OrderBy(c => c == "line_manager"));
        Assert.Contains("Your direct manager (role: Line Manager) can see where you were and when",
            await _h.ScalarAsync<string>("select who_sees ->> 'en' from hrm.trail_notices where company_id = $1 and version_no = 1 and language = 'en'", Ct, r.Org.Company), StringComparison.Ordinal); // what was accepted for the first day
        await r.DecideAsync("accepted", version: 2);

        // The next day: each role its own part and nothing more. The route alone holds no time, not even in an id.
        r.ClockTo("08:00", days: 1);
        var session = await r.CheckInAsync();
        r.ClockTo("11:00", days: 1);
        Assert.Equal(3, TrailRig.Verdict(await r.SendAsync(session, [.. new[] { "09:00", "09:30", "10:00" }.Select((t, i) => TrailRig.Point(r.At(t, 1), North(350m * (i + 1))))])).Stored);
        await OutAsync(r);
        r.ClockTo("12:00", days: 1);
        var next = r.Day.AddDays(1);
        Assert.Equal(["closedAt", "date", "gaps", "openedAt", "sessionId"], Sessions(await TeamAsync(r, manager, next)).Single().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var routed = await TeamAsync(r, boss, next);
        var route = Sessions(routed).Single();
        Assert.Equal(["date", "line"], route.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(8, route.GetProperty("line")[0].GetArrayLength()); // 700 m drawn every 100 m, from three points
        Assert.DoesNotMatch(@"\d\d:\d\d", routed.Body);
        Assert.DoesNotContain(session.ToString(), routed.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.trail_points' and fields = '{route}' and row_count = 3", boss));
        Assert.Equal(1, (await _h.GetAsync(boss, $"{Root}/people?companyId={r.Org.Company}&date={Iso(next)}", Ct)).Json.GetProperty("total").GetInt32());

        // Taking the line away needs nobody else and asks nobody again; leaving the field out keeps the lines as they are.
        Assert.Equal(HttpStatusCode.Created, (await Save(null, 2)).Status);
        Assert.Single(Sessions(await TeamAsync(r, boss, next)));
        Assert.Equal(HttpStatusCode.Created, (await Save(Lines(("line_manager", "direct", true, false, false)), 3)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await TeamAsync(r, boss, next)).Status);
        var policy = await _h.GetAsync(r.Org.Hr, $"{Root}/policy?companyId={r.Org.Company}", Ct);
        Assert.Equal(JsonValueKind.Null, policy.Json.GetProperty("missing").ValueKind);
        Assert.Equal("line_manager", policy.Json.GetProperty("rules").GetProperty("viewers").EnumerateArray().Single().GetProperty("role").GetString());
        Assert.True((await _h.GetAsync(r.Location.User, $"{Root}/my", Ct)).Json.GetProperty("recorded").GetBoolean());

        // The database: a notice is never published without who sees the trail, and what it said never changes.
        Assert.Equal("ck_trail_notices_rules", (await Assert.ThrowsAsync<PostgresException>(() =>
            _h.ExecAsync("""update hrm.trail_notices set who_sees = '{"en": "Nobody"}' where company_id = $1 and version_no = 2""", Ct, r.Org.Company))).ConstraintName);
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Fact]
    public async Task CR_199_R_2155_a_new_manager_sees_only_the_days_the_person_reported_to_them_and_the_old_one_nothing_any_more()
    {
        var r = await TrailRig.CreateAsync(_h);
        for (var day = 0; day < 2; day++)
        {
            if (day == 1)
            {
                // From the second day on the person reports to somebody else.
                var newer = Guid.CreateVersion7();
                await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2 where employment_id = $1 and valid_to is null", Ct, r.Location.Employment, r.Day.AddDays(1));
                await _h.ExecAsync("""
                    insert into hrm.employment_assignments
                    select (jsonb_populate_record(a, jsonb_build_object('id', $2::uuid, 'valid_from', $3::date, 'valid_to', null, 'manager_employment_id', (select id from hrm.employments where user_ref = $4)))).*
                    from hrm.employment_assignments a where a.employment_id = $1 and a.valid_to = $3
                    """, Ct, r.Location.Employment, newer, r.Day.AddDays(1), r.Location.BossUser);
                r.ClockTo("08:00", days: 1);
            }

            var session = await r.CheckInAsync();
            r.ClockTo("10:00", day);
            Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:00", day), North(50m))])).Stored);
            await OutAsync(r);
            r.ClockTo("11:00", day);
            if (day == 0)
            {
                Assert.Single(Sessions(await TeamAsync(r, r.Location.ManagerUser, r.Day)));
            }
        }

        Assert.Equal(Iso(r.Day.AddDays(1)), Sessions(await TeamAsync(r, r.Location.BossUser, r.Day, r.Day.AddDays(1))).Single().GetProperty("date").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await TeamAsync(r, r.Location.ManagerUser, r.Day)).Status);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task CR_199_R_1932_R_2151_a_covered_person_decides_nothing_about_any_version_and_the_second_person_reads_the_rule_and_that_it_is_a_change(bool elsewhere)
    {
        var r = await TrailRig.CreateAsync(_h);
        var (own, ownUser) = await r.Org.HireAsync("hr_admin");
        var first = await r.AssignAsync(r.Named(await r.EarliestAsync(), null, own, r.Location.Employment));
        r.ClockTo("08:00", days: 1);
        var later = r.Day.AddDays(20);
        Task<Answer> Change(Guid user, Guid id, long version, params Guid[] who)
        {
            var body = r.Named(later, null, who);
            body["rowVersion"] = version;
            return _h.PostAsync(user, $"{Root}/assignments/{id}/change", body, Ct);
        }

        var running = first.GetProperty("id").GetGuid();
        var planned = await Change(r.Org.Hr, running, 1, r.Location.Employment);
        Assert.True(planned.Status == HttpStatusCode.Created, planned.Body);
        var second = planned.Json.GetProperty("id").GetGuid();

        // The planned version does not name them, the running one does: they neither end, change nor approve through it (P03, Q04).
        Says(await _h.PostAsync(ownUser, $"{Root}/assignments/{second}/end", new { rowVersion = 1 }, Ct), HttpStatusCode.Forbidden, "errors.hrm.trail.own");
        Says(await Change(ownUser, second, 1, r.Location.Employment), HttpStatusCode.Forbidden, "errors.hrm.trail.own");
        Says(await _h.PostAsync(ownUser, $"{Root}/assignments/{running}/end", new { rowVersion = 2 }, Ct), HttpStatusCode.Conflict, "concurrency");
        var held = await Change(r.Org.Hr, second, 1, r.Location.Employment, r.Location.ManagerEmployment, (await r.Org.HireAsync()).Employment);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Says(await r.ApproveAsync(ownUser, request), HttpStatusCode.Forbidden, "errors.hrm.trail.own_approval");
        Says(await _h.PostAsync(ownUser, $"/api/iam/maker-checker-requests/{request}/reject", new { reason = "no" }, Ct), HttpStatusCode.Forbidden, "errors.hrm.trail.own_approval"); // nor the other way (R-1997)
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where id = $1 and ended_at is null and withdrawn_at is null and valid_to = $2", running, later));

        // A change says that it is one.
        var reads = await ReadsAsync(r.Second, request);
        Assert.Equal((Iso(later), "1", "3"), (Detail(reads, "hrm.trail.detail.changes").GetProperty("date").GetString(), Detail(reads, "hrm.trail.detail.people_before").GetProperty("text").GetString(),
            Detail(reads, "hrm.trail.detail.people").GetProperty("text").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await r.ApproveAsync(r.Second, request)).Status);

        // A rule is read in words, in both languages (P04).
        var rule = r.Named(await r.EarliestAsync(), null);
        rule.Remove("employmentIds");
        (rule["targetKind"], rule["rule"]) = ("rule", new { conditions = new object[] { new { attribute = "employee_type", @operator = "equals", values = new[] { "permanent" } }, new { attribute = "unit", @operator = "in", values = new[] { r.Org.Place.OrgUnit }, subUnits = true } } });
        var maker = await _h.UserAsync(Ct, null, "hr_admin");
        var asked = await _h.PostAsync(maker, Root + "/assignments", rule, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        reads = await ReadsAsync(r.Second, asked.Json.GetProperty("requestId").GetGuid());
        Assert.Equal("Permanent", Detail(reads, "hrm.field_journey.rule.employee_type.equals").GetProperty("names").GetProperty("en").GetString());
        var unit = Detail(reads, "hrm.field_journey.rule.unit_and_below.in").GetProperty("names").GetProperty("en").GetString();
        Assert.False(string.IsNullOrEmpty(unit) || Guid.TryParse(unit, out _), unit);
        Assert.DoesNotContain(reads.EnumerateArray(), d => d.GetProperty("label").GetString() == "hrm.trail.detail.changes");

        // The maker is checked again at the approval: they have joined the people of the rule since.
        await _h.LinkAsync(own, maker, elsewhere, Ct);
        Says(await r.ApproveAsync(r.Second, asked.Json.GetProperty("requestId").GetGuid()), HttpStatusCode.Forbidden, "errors.hrm.trail.own");
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, own, ownUser);

        // Somebody who may assign but not read employees cannot name one, and learns nothing.
        var narrow = await _h.UserAsync(Ct);
        await _h.AssignAsync(narrow, await _h.RoleAsync(Ct, ["hrm.trails.assign"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Says(await _h.PostAsync(narrow, Root + "/assignments", r.Named(await r.EarliestAsync(), null, r.Location.Employment), Ct), HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
    }

    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task CR_199_R_2153_the_purge_goes_on_until_nothing_is_left_and_nobody_else_sees_a_position_past_its_last_day()
    {
        var r = await TrailRig.CreateAsync(_h, retentionDays: 60);
        var session = await r.CheckInAsync();
        r.ClockTo("11:00");
        Assert.Equal(5, TrailRig.Verdict(await r.SendAsync(session, Points(r, "08:30", "09:00", "09:30", "10:00", "10:30"))).Stored);
        await OutAsync(r);
        await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct);
        async Task<(int Hr, int Manager, int Own)> SeenAsync() => (
            Sessions(await _h.GetAsync(r.Second, $"{Root}/person?employmentId={r.Location.Employment}&date={Iso(r.Day)}&purpose=TEST", Ct)).Single().GetProperty("points").GetArrayLength(),
            Sessions(await TeamAsync(r, r.Location.ManagerUser, r.Day)).Single().GetProperty("places").GetArrayLength(),
            Sessions(await _h.GetAsync(r.Location.User, $"{Root}/my/day?date={Iso(r.Day)}", Ct)).Single().GetProperty("points").GetArrayLength());

        r.ClockTo("10:00", days: 3);
        Assert.Equal((5, 5, 5), await SeenAsync());
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 1, basedOn: 1)); // the company keeps less from now on
        Assert.Equal((0, 0, 5), await SeenAsync()); // before any purge has run

        // A legal hold keeps them, for HR alone.
        var hold = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.employments', $3, 'TEST dispute.pdf', 'application/pdf', 10, 'x', $5, 1, true, 'clean', true, 'TEST dispute', 1, now(), $4, now(), $4, 1)
            """, Ct, hold, r.Org.Company, r.Location.Employment, BaselineSeed.SystemUserId, "tenants/x/files/" + hold);
        Assert.Equal((5, 0, 5), await SeenAsync());
        await _h.ExecAsync("update doc.files set legal_hold = false where id = $1", Ct, hold);

        var (batch, budget) = (TrailPurgeJob.Batch, TrailPurgeJob.Budget);
        try
        {
            (TrailPurgeJob.Batch, TrailPurgeJob.Budget) = (2, TimeSpan.Zero); // no time: the log says what is left
            Assert.Contains($"company {r.Org.Company:D}: 0 position(s) cleared; 5 left for the next run", string.Join("|", await r.RunJobAsync(fx, "hrm.trail_purge")), StringComparison.Ordinal);
            TrailPurgeJob.Budget = budget;
            Assert.Contains($"company {r.Org.Company:D}: 5 position(s) cleared; 0 left for the next run", string.Join("|", await r.RunJobAsync(fx, "hrm.trail_purge")), StringComparison.Ordinal);
        }
        finally
        {
            (TrailPurgeJob.Batch, TrailPurgeJob.Budget) = (batch, budget);
        }

        Assert.Equal((0, 0, 0), await SeenAsync());
    }

    [Fact]
    public async Task CR_199_R_2154_R_1937_a_late_pause_or_check_out_clears_a_second_phone_or_person_sends_nothing_and_shorter_keeping_counts_in_a_running_session()
    {
        var r = await TrailRig.CreateAsync(_h, retentionDays: 30);
        var session = await r.CheckInAsync();
        r.ClockTo("09:15");
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, Points(r, "09:10"))).Stored);
        r.ClockTo("09:40");
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:30"), North(400m))], [new { kind = "pause", from = r.At("09:00"), to = r.At("09:20") }])).Stored);
        Assert.Equal("open - 1/1", await r.StateAsync(session)); // the point of 09:10 lies in the pause learnt of now (P07)

        // The company keeps less from now on: also for what this session still sends.
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 5, basedOn: 1));
        r.ClockTo("10:00");
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, [TrailRig.Point(r.At("09:50"), North(700m))])).Stored);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and retention_until = $2", session, r.Day.AddDays(5)));

        // A second phone of the person: its check-in ends the first one's session, and it cannot send into it.
        var (device, sign) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $1::text, 'android', '1.4.0', 'Second phone', 'trusted', '{}'::jsonb, $3, $3, $3, $2, $3, $2)
            """, Ct, device, r.Location.User, _h.Clock.UtcNow);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by) values ($1, $2, $3, $3, $4, $1::text, $5, $3, $2)
            """, Ct, sign, r.Location.User, _h.Clock.UtcNow, _h.Clock.UtcNow.AddDays(30), device);
        var other = _h.Fixture.SessionToken(_h.Code, r.Location.User, sign, device);
        Says(await r.SendAsync(session, Points(r, "09:55"), token: other), HttpStatusCode.Conflict, "errors.hrm.trail.session_unknown");
        var moved = await r.Location.PunchAsync("in", North(10m), token: other);
        Assert.True(moved.Json.TryGetProperty("trail", out var trail), moved.Body);
        Assert.Equal("device_ended 10:00 2/2", await r.StateAsync(session));
        var newer = trail.GetProperty("sessionId").GetGuid();
        Assert.NotEqual(session, newer);
        r.ClockTo("10:20");
        Says(await r.SendAsync(newer, Points(r, "10:10")), HttpStatusCode.Conflict, "errors.hrm.trail.session_unknown"); // the first phone into the second one's

        // The session is another person's than the one signed in on the phone (who works here too), and then the person's own once they have left.
        var colleague = (await r.Org.HireAsync()).Employment;
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, r.Location.Employment);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, colleague, r.Location.User);
        Says(await r.SendAsync(newer, Points(r, "10:10"), token: other), HttpStatusCode.Conflict, "errors.hrm.trail.session_unknown");
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, colleague);
        await _h.ExecAsync("update hrm.employments set user_ref = $2, status = 'separated' where id = $1", Ct, r.Location.Employment, r.Location.User);
        Says(await r.SendAsync(newer, Points(r, "10:10"), token: other), HttpStatusCode.Conflict, "errors.hrm.trail.session_unknown");
        await _h.ExecAsync("update hrm.employments set status = 'active' where id = $1", Ct, r.Location.Employment);
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(newer, Points(r, "10:10"), token: other)).Stored);

        // HR of another company of the same customer: like somebody who does not exist.
        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("hr_admin", Ct), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        await _h.PostAsync(elsewhere, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(elsewhere, $"{Root}/person?employmentId={r.Location.Employment}&date={Iso(r.Day)}&purpose=TEST", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(elsewhere, $"{Root}/people?companyId={r.Org.Company}", Ct)).Status);

        // A check-in that arrives after the gate has reported the check-out: only what lies between them.
        r = await TrailRig.CreateAsync(_h);
        r.ClockTo("10:00");
        await r.GatePunchAsync("out", r.At("09:30"));
        var late = await r.Location.PunchAsync("in", North(10m), r.At("09:00"), offline: true);
        Assert.True(late.Json.TryGetProperty("trail", out trail), late.Body);
        Assert.Equal("check_out 09:30 0/0", await r.StateAsync(trail.GetProperty("sessionId").GetGuid()));
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Fact]
    public async Task CR_199_R_2159_a_line_shows_only_what_the_role_s_own_scope_and_reach_cover_and_a_running_session_keeps_its_shorter_time()
    {
        var r = await TrailRig.CreateAsync(_h, retentionDays: 5);
        var boss = r.Location.BossUser; // two levels above the person
        var role = await _h.RoleAsync(Ct, ["hrm.trails.read_team"], [("*", "all")]);
        var area = await CodeAsync(role);
        Dictionary<string, object?> Rules(string reach, int basedOn)
        {
            var rules = TrailRig.Rules(r.Org.Company, retentionDays: 30, basedOn: basedOn);
            rules["viewers"] = new object[] { new { role = "line_manager", reach = "direct", periods = true, route = true, times = true }, new { role = area, reach, periods = true, route = true, times = true } };
            return rules;
        }

        // The company keeps longer from now on (and asks again): a session that runs keeps the shorter time it began with.
        var session = await r.CheckInAsync();
        r.ClockTo("09:00");
        await r.RulesAsync(Rules("below", 1));
        await r.NoticeAsync();
        r.ClockTo("09:05");
        await r.DecideAsync("accepted", version: 2);
        r.ClockTo("10:00");
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, Points(r, "09:50"))).Stored);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_points where session_id = $1 and retention_until = $2", session, r.Day.AddDays(5)));
        await OutAsync(r);

        // A session under the new rules, which the area role may see.
        r.ClockTo("10:10");
        session = await r.CheckInAsync();
        r.ClockTo("11:00");
        Assert.Equal(1, TrailRig.Verdict(await r.SendAsync(session, Points(r, "10:30"))).Stored);
        await OutAsync(r);
        r.ClockTo("12:00");
        async Task<int> PeopleAsync() => (await _h.GetAsync(boss, $"{Root}/people?companyId={r.Org.Company}&date={Iso(r.Day)}", Ct)).Json.GetProperty("total").GetInt32();

        // The role given for another company: its line opens nothing here, whatever its reach (the viewer's other role, line manager, reaches direct reports only).
        await _h.AssignAsync(boss, role, await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        Assert.Equal((HttpStatusCode.NotFound, 0), ((await TeamAsync(r, boss, r.Day)).Status, await PeopleAsync()));
        await _h.AssignAsync(boss, role, r.Org.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(session, Sessions(await TeamAsync(r, boss, r.Day)).Single().GetProperty("sessionId").GetGuid());
        Assert.Equal(1, await PeopleAsync());

        // Direct reports only from now on: the role's data scope still holds everybody, the line does not.
        await r.RulesAsync(Rules("direct", 2));
        Assert.Equal((HttpStatusCode.NotFound, 0), ((await TeamAsync(r, boss, r.Day)).Status, await PeopleAsync()));

        // Beside a role that sees everybody below, a role of direct reports still sees direct reports only (review S1.81b-r1 L4).
        var wide = Rules("direct", 3);
        var other = await CodeAsync(await _h.RoleAsync(Ct, ["hrm.trails.read_team"], [("*", "all")]));
        wide["viewers"] = ((object[])wide["viewers"]!).Append(new { role = other, reach = "below", periods = true, route = true, times = true }).ToArray();
        await r.RulesAsync(wide);
        Assert.Equal((HttpStatusCode.NotFound, 0), ((await TeamAsync(r, boss, r.Day)).Status, await PeopleAsync()));
    }

    [Fact]
    public async Task CR_199_R_2157_the_database_refuses_to_withdraw_a_version_that_has_begun_and_an_end_in_the_past()
    {
        var r = await TrailRig.BareAsync(_h);
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.trail_assignments (id, company_id, series_id, version_no, target_kind, include_sub_units, people_count, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $1, 1, 'employees', false, 1, 'TEST', current_date - 30, current_date + 30, now(), $3, now(), $3)
            """, Ct, id, r.Org.Company, r.Org.Hr);
        async Task Refused(string change) => Assert.Equal("ck_trail_assignments_rules",
            (await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync($"update hrm.trail_assignments set {change}, updated_at = now() where id = $1", Ct, id))).ConstraintName);
        await Refused("withdrawn_at = now(), withdrawn_by = created_by");
        await Refused("valid_to = current_date - 20");
        await Refused("ended_at = now() - interval '40 days', ended_by = created_by"); // R-2159: before its first day
        await _h.ExecAsync("update hrm.trail_assignments set valid_to = current_date + 1, ended_at = now(), ended_by = created_by, updated_at = now() where id = $1", Ct, id);
    }
}
