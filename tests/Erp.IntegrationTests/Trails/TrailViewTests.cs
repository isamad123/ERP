#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// Who sees what of a trail (slice S1.81b, CR-199 Part B section 4; R-1939, R-1941 to R-1943): the person everything of their own at once; the line manager what the company's rules show the role (R-1949,
/// here the start: the route, the time at each place and when recording ran) of direct reports; HR one person's one day after the acceptable use and with a purpose; nobody a session that runs; every look recorded; the export always held.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "CR-199")]
[Trait("Requirement", "FR-HRM-PRV-11")]
public sealed class TrailViewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = TrailRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => TrailRig.Iso(d);

    /// <summary>At most how many decimals: four at a supervisor's place.</summary>
    private static int Decimals(decimal d) => Math.Round(d, 4) == d ? 4 : 6;

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private static readonly (decimal Lat, decimal Lon) First = LocationRig.North(120m), Second = LocationRig.North(340m), Third = LocationRig.North(560m);

    /// <summary>A day of three points with a pause between the second and the third, ended by a check-out at 12:00.</summary>
    private async Task<(TrailRig Rig, Guid Session)> DayAsync()
    {
        var r = await TrailRig.CreateAsync(_h);
        var session = await r.CheckInAsync();
        r.ClockTo("11:55");
        var sent = await r.SendAsync(session, [TrailRig.Point(r.At("09:00"), First), TrailRig.Point(r.At("10:00"), Second), TrailRig.Point(r.At("11:00"), Third)],
            [new { kind = "pause", from = r.At("10:20"), to = r.At("10:40") }, new { kind = "battery", from = r.At("10:40"), to = r.At("10:50") }]);
        Assert.Equal(3, TrailRig.Verdict(sent).Stored);
        r.ClockTo("12:00");
        return (r, session);
    }

    private Task<Answer> TeamAsync(TrailRig r, Guid user, DateOnly from, DateOnly? to = null) =>
        _h.GetAsync(user, $"{Root}/team?employmentId={r.Location.Employment}&from={Iso(from)}&to={Iso(to ?? from)}", Ct);

    private Task<Answer> PersonAsync(TrailRig r, Guid user, string? purpose = "Complaint 77") =>
        _h.GetAsync(user, $"{Root}/person?employmentId={r.Location.Employment}&date={Iso(r.Day)}{(purpose is null ? null : "&purpose=" + Uri.EscapeDataString(purpose))}", Ct);

    private static List<JsonElement> Sessions(Answer a)
    {
        Assert.True(a.Status == HttpStatusCode.OK, a.Body);
        return [.. a.Json.GetProperty("sessions").EnumerateArray()];
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Fact]
    public async Task CR_199_R_1941_no_live_view_a_manager_sees_what_the_rules_show_and_only_direct_reports_and_every_look_is_recorded()
    {
        var (r, session) = await DayAsync();
        await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct);

        // The session runs: the person sees it, nobody else, and the empty look is recorded.
        var mine = Sessions(await _h.GetAsync(r.Location.User, $"{Root}/my/day?date={Iso(r.Day)}", Ct)).Single();
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("closedAt").ValueKind);
        Assert.Equal([First.Lat, Second.Lat, Third.Lat], mine.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("latitude").GetDecimal()));
        Assert.Equal(["pause", "battery"], mine.GetProperty("gaps").EnumerateArray().Select(g => g.GetProperty("kind").GetString()));
        Assert.Empty(Sessions(await TeamAsync(r, r.Location.ManagerUser, r.Day)));
        Assert.Empty(Sessions(await PersonAsync(r, r.Second)));
        Assert.Equal(2L, await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.trail_points' and row_count = 0 and view_scope like $1", $"%employment={r.Location.Employment:D};view=trail%"));

        // Ended, and still closed until the display delay of fifteen minutes has passed.
        Assert.Equal(HttpStatusCode.Created, (await r.Location.PunchAsync("out", LocationRig.North(10m))).Status);
        r.ClockTo("12:14");
        Assert.Empty(Sessions(await TeamAsync(r, r.Location.ManagerUser, r.Day)));
        r.ClockTo("12:15");
        var team = await TeamAsync(r, r.Location.ManagerUser, r.Day, r.Day.AddDays(6));
        var seen = Sessions(team).Single();
        Assert.Equal(session, seen.GetProperty("sessionId").GetGuid());

        // Two stretches of rounded positions, the time at each place, one gap from-to, whatever it was, and no word of why.
        Assert.Equal([2, 1], seen.GetProperty("line").EnumerateArray().Select(s => s.GetArrayLength()));
        Assert.Equal(Math.Round(First.Lat, 4, MidpointRounding.AwayFromZero), seen.GetProperty("line")[0][0][0].GetDecimal());
        Assert.Equal([(r.At("09:00"), 4), (r.At("10:00"), 4), (r.At("11:00"), 4)], seen.GetProperty("places").EnumerateArray().Select(p => (p.GetProperty("at").GetDateTimeOffset(), Decimals(p.GetProperty("place")[0].GetDecimal()))));
        var gap = seen.GetProperty("gaps").EnumerateArray().Single();
        Assert.Equal((r.At("10:20"), r.At("10:50")), (gap.GetProperty("from").GetDateTimeOffset(), gap.GetProperty("to").GetDateTimeOffset()));
        Assert.False(gap.TryGetProperty("kind", out _));
        Assert.All(new[] { "pause", "battery", "latitude", "accuracy", "refused", "check_out", Num(First.Lat), Num(Third.Lat) }, word => Assert.DoesNotContain(word, team.Body, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.trail_points' and fields = '{periods,route,times}' and row_count = 3 and view_scope = $2", r.Location.ManagerUser,
            $"company={r.Org.Company:D};from={Iso(r.Day)};to={Iso(r.Day.AddDays(6))};employment={r.Location.Employment:D};view=trail_team"));

        // Eight days, a colleague, the manager's manager (whose data scope may reach further) and the person through the manager's page: nothing.
        Assert.Contains("errors.hrm.trail.range_too_long", (await TeamAsync(r, r.Location.ManagerUser, r.Day, r.Day.AddDays(7))).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await TeamAsync(r, r.Location.BossUser, r.Day)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await TeamAsync(r, r.Location.User, r.Day)).Status);
        var wide = await _h.UserAsync(Ct);
        await _h.AssignAsync(wide, await _h.RoleAsync(Ct, ["hrm.trails.read_team", "hrm.employments.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await TeamAsync(r, wide, r.Day)).Status); // the right with every scope still shows only one's own direct reports
        Assert.Equal(HttpStatusCode.Forbidden, (await PersonAsync(r, r.Location.ManagerUser)).Status);

        // The people to choose from: the manager's own; none for the manager above; HR all of them, names access-logged.
        foreach (var (user, total) in new[] { (r.Location.ManagerUser, 1), (r.Location.BossUser, 0), (r.Second, 1) })
        {
            var people = await _h.GetAsync(user, $"{Root}/people?companyId={r.Org.Company}&date={Iso(r.Day)}", Ct);
            Assert.True(people.Status == HttpStatusCode.OK, people.Body);
            Assert.Equal(total, people.Json.GetProperty("total").GetInt32());
        }
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Fact]
    public async Task CR_199_R_1941_R_1942_hr_sees_one_day_after_the_acceptable_use_and_with_a_purpose_and_support_executives_and_finance_nothing()
    {
        var (r, _) = await DayAsync();
        Assert.Equal(HttpStatusCode.Created, (await r.Location.PunchAsync("out", LocationRig.North(10m))).Status);
        r.ClockTo("13:00");
        var refused = await PersonAsync(r, r.Second);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.trail.use_not_acknowledged", refused.Body, StringComparison.Ordinal);
        Assert.Equal(1, refused.Json.GetProperty("version").GetInt32());

        // The acceptance of the punches' evidence (S1.64c) is not this one.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Second, LocationRig.Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await PersonAsync(r, r.Second)).Status);
        Assert.False((await _h.GetAsync(r.Second, Root + "/use", Ct)).Json.GetProperty("acknowledged").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 2, language = "en" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        Assert.Contains("errors.hrm.trail.purpose_required", (await PersonAsync(r, r.Second, null)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.trail.date_required", (await _h.GetAsync(r.Second, $"{Root}/person?employmentId={r.Location.Employment}&purpose=x", Ct)).Body, StringComparison.Ordinal);

        var seen = Sessions(await PersonAsync(r, r.Second)).Single();
        Assert.Equal([First.Lat, Second.Lat, Third.Lat], seen.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("latitude").GetDecimal()));
        Assert.Equal("check_out", seen.GetProperty("closeReason").GetString());
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.trail_points' and fields = '{position}' and row_count = 3 and purpose = 'Complaint 77'", r.Second));

        // R-1948 (the rule of R-1929): the permission alone opens no position. A role that hides restricted fields is refused; one that shows them is served.
        foreach (var (access, status) in new[] { ("hidden", HttpStatusCode.Forbidden), ("masked", HttpStatusCode.Forbidden), ("read_only", HttpStatusCode.OK) })
        {
            var viewer = await _h.UserAsync(Ct);
            await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.trails.read_person"], [("*", "all")], [("*", "class:restricted", access)]), null, _h.Today.AddDays(-1), null, Ct);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(viewer, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
            var answer = await PersonAsync(r, viewer);
            Assert.True(answer.Status == status, access + ": " + answer.Body);
        }

        foreach (var role in new[] { "executive", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "auditor", "tenant_admin", "employee" }) // the auditor holds every hrm.*.read
        {
            var user = await _h.UserAsync(Ct, null, role);
            Assert.True((await PersonAsync(r, user)).Status == HttpStatusCode.Forbidden, role);
            Assert.True((await TeamAsync(r, user, r.Day)).Status == HttpStatusCode.Forbidden, role);
            Assert.True((await _h.GetAsync(user, $"{Root}/people?companyId={r.Org.Company}", Ct)).Status == HttpStatusCode.Forbidden, role);
        }
    }

    [Trait("Requirement", "FR-ADM-DAT-04")]
    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1943_an_export_names_its_case_always_waits_for_a_second_person_and_is_watermarked()
    {
        var (r, _) = await DayAsync();
        Assert.Equal(HttpStatusCode.Created, (await r.Location.PunchAsync("out", LocationRig.North(10m))).Status);
        r.ClockTo("13:00");
        await _h.PostAsync(r.Second, Root + "/use/acknowledge", new { version = 1, language = "en" }, Ct);
        async Task<Guid> ExporterAsync(Guid user, params string[] permissions)
        {
            await _h.AssignAsync(user, await _h.RoleAsync(Ct, permissions, [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
            return user;
        }

        await ExporterAsync(r.Second, "itg.exports.run");
        var columns = new[] { "employeeNo", "capturedAt", "latitude", "longitude" }.Select(c => new { field = c, label = c }).ToArray();
        Task<Answer> Ask(object query) => _h.PostAsync(r.Second, "/api/itg/exports", new { source = "hrm.trail_day", query, format = "csv", companyId = r.Org.Company, language = "en", columns, reason = "TEST court order" }, Ct);
        Assert.Contains("errors.hrm.trail.case_required", (await Ask(new { employmentId = r.Location.Employment, date = Iso(r.Day) })).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.trail.date_required", (await Ask(new { employmentId = r.Location.Employment, @case = "C-9" })).Body, StringComparison.Ordinal);

        // No export setting is on in this company, and still it waits.
        var asked = await Ask(new { employmentId = r.Location.Employment, date = Iso(r.Day), @case = "C-9" });
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        var view = (await _h.GetAsync(r.Second, $"/api/itg/exports/{id}", Ct)).Json;
        var request = await _h.ScalarAsync<Guid>("select id from iam.maker_checker_requests where action_type = 'itg.export.run' and requested_by = $1 and status = 'pending'", Ct, r.Second);
        Assert.NotEqual("done", view.GetProperty("status").GetString());
        var approver = await ExporterAsync(await _h.UserAsync(Ct), "itg.exports.approve");

        // R-2152: the approver reads whose trail, which day and which case.
        var details = (await _h.GetAsync(approver, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(q => q.GetProperty("id").GetGuid() == request)
            .GetProperty("details").EnumerateArray().ToDictionary(d => d.GetProperty("label").GetString()!, d => d);
        Assert.Equal((await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.Location.Employment), Iso(r.Day), "C-9"),
            (details["hrm.trail.detail.export_employee"].GetProperty("text").GetString(), details["hrm.trail.detail.export_day"].GetProperty("date").GetString(), details["hrm.trail.detail.export_case"].GetProperty("text").GetString()));
        var approved = await r.ApproveAsync(approver, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        await using (var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        var done = await _h.GetAsync(r.Second, $"/api/itg/exports/{id}", Ct);
        Assert.True(done.Text("status") == "done", done.Body);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.Second));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var csv = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.All(new[] { First.Lat, Second.Lat, Third.Lat }, lat => Assert.Contains(Num(lat), csv, StringComparison.Ordinal));
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and action = 'export' and entity_type = 'hrm.trail_points' and purpose = 'C-9' and row_count = 3", r.Second));

        // Never as a scheduled report.
        await ExporterAsync(r.Second, "itg.report_schedules.manage");
        var scheduled = await _h.PostAsync(r.Second, "/api/itg/scheduled-reports", new
        {
            name = "Trail", source = "hrm.trail_day", companyId = r.Org.Company, format = "csv", language = "en", columns = columns.Select(c => c.field), frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi",
            recipients = new[] { r.Second },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, scheduled.Status);
    }
}
