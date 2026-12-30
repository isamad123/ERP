#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tasks;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// Field journeys of stops through the real API, access engine, receipt filter and PostgreSQL (slice S1.81a, CR-199 Part A; R-1915 to R-1925): who may be assigned, by whom and from when; the
/// second person; what the person, the line manager and HR see of a day, and that every look is recorded; days outside an assignment stay closed; a position never reaches a log.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "CR-199")]
public sealed partial class FieldJourneyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = LocationRig.Root;
    private const string Assignments = Root + "/journey-assignments";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
        await LocationRig.LicenseAsync(fx, _h.Code);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    /// <summary>The company's number of people one person alone may assign (a held setting: two administrators).</summary>
    private async Task AllowAloneAsync(LocationRig r, int people)
    {
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(r.Admin, "/api/cfg/settings/hrm.att.journey_approval_above", new { layer = "company", scopeId = r.Org.Company, value = people, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body); // R-1918: the number itself is changed by two people
        var approved = await ApproveAsync(second, held.Json.GetProperty("requestId").GetGuid());
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private Task<Answer> ApproveAsync(Guid user, Guid request) => _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/approve", new { comment = "ok" }, Ct);

    private static object Named(LocationRig r, DateOnly from, DateOnly? to = null, long? rowVersion = null, params Guid[] employments) => new
    {
        companyId = r.Org.Company, targetKind = "employees", employmentIds = employments, validFrom = Iso(from), validTo = to is { } t ? Iso(t) : null, note = "Meter readers of the west", rowVersion,
    };

    private async Task<JsonElement> AssignedAsync(LocationRig r, DateOnly from, params Guid[] employments)
    {
        var made = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, from, employments: employments), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private async Task<Answer> JourneyAsync(Guid user, Guid employment, DateOnly day, string? more = null) =>
        await _h.GetAsync(user, $"{Root}/journeys?employmentId={employment}&date={Iso(day)}{more}", Ct);

    private static List<JsonElement> Stops(Answer journey) => [.. journey.Json.GetProperty("stops").EnumerateArray()];

    private async Task<Guid> AcknowledgedHrAsync()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        return hr;
    }

    private async Task<PostgresException> RefusedAsync(string sql, params object[] values) => await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));

    /// <summary>A task of the employee at the factory that takes a position when started, assigned by the line manager and acknowledged.</summary>
    private async Task<(Guid Id, string Title)> TaskAsync(LocationRig r)
    {
        var code = TaskRig.Code("j");
        var type = await _h.PostAsync(r.Org.Hr, "/api/hrm/task-types", new
        {
            companyId = r.Org.Company, code, name = new { en = "Visit " + code }, locationPolicy = new { events = new[] { "start" }, outOfArea = "flag", requiresAssignedLocation = true },
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var title = "Read the meter at gate " + code;
        var draft = await _h.PostAsync(r.ManagerUser, TaskRig.Tasks, new { companyId = r.Org.Company, typeCode = code, title, dueAt = _h.Clock.UtcNow.AddDays(1), assignedLocation = new { siteId = r.Site } }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("id").GetGuid();
        var assigned = await _h.PostAsync(r.ManagerUser, $"{TaskRig.Tasks}/{id}/assign", new { assignees = new[] { new { kind = "employee", id = r.Employment } } }, Ct);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{TaskRig.Tasks}/{id}/acknowledge", new { }, Ct)).Status);
        return (id, title);
    }

    private async Task StartAsync(LocationRig r, Guid task, (decimal Lat, decimal Lon) at, string? reason = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), r.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{TaskRig.Tasks}/{task}/start")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { location = new { status = "ok", latitude = at.Lat, longitude = at.Lon, accuracyM = 10m, mockLocation = false, reason } }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", LocationRig.Key());
        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1918_without_a_company_number_every_assignment_waits_for_a_second_person_who_is_neither_the_maker_nor_covered()
    {
        var r = await LocationRig.CreateAsync(_h);
        var tomorrow = r.FirstDay.AddDays(1);
        var second = await _h.UserAsync(Ct, null, "hr_admin");

        var preview = await _h.PostAsync(r.Org.Hr, Assignments + "/preview", Named(r, tomorrow, employments: r.Employment), Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal((1, true, false), (preview.Json.GetProperty("total").GetInt32(), preview.Json.GetProperty("needsSecondPerson").GetBoolean(), preview.Json.GetProperty("includesYou").GetBoolean()));

        var held = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: r.Employment), Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.field_journeys where company_id = $1", r.Org.Company));
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.False((await ApproveAsync(r.Org.Hr, request)).Status == HttpStatusCode.OK); // never the maker

        // An approver the assignment covers is refused too, whatever their role.
        var (coveredEmployment, coveredUser) = await r.Org.HireAsync("hr_admin");
        var both = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: [r.Employment, coveredEmployment]), Ct);
        Assert.True(both.Status == HttpStatusCode.Accepted, both.Body);
        var own = await ApproveAsync(coveredUser, both.Json.GetProperty("requestId").GetGuid());
        Assert.True(own.Status == HttpStatusCode.Forbidden, own.Body);
        Assert.Contains("errors.hrm.field_journey.own_approval", own.Body, StringComparison.Ordinal);

        var approved = await ApproveAsync(second, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where company_id = $1 and created_by = $2 and approved_by = $3 and people_count = 1 and valid_from = $4", r.Org.Company, r.Org.Hr, second, tomorrow));

        // Approved after its first day has come: it starts the day after, never on a day already lived.
        r.ClockTo(3, "10:00");
        var late = await ApproveAsync(second, both.Json.GetProperty("requestId").GetGuid());
        Assert.True(late.Status == HttpStatusCode.OK, late.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where company_id = $1 and people_count = 2 and valid_from = $2", r.Org.Company, r.FirstDay.AddDays(4)));

        // One whose last day has come meanwhile can no longer be approved.
        var brief = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, r.FirstDay.AddDays(4), r.FirstDay.AddDays(5), employments: r.ManagerEmployment), Ct);
        Assert.True(brief.Status == HttpStatusCode.Accepted, brief.Body);
        r.ClockTo(4, "10:00");
        Assert.Contains("errors.hrm.field_journey.approval_too_late", (await ApproveAsync(second, brief.Json.GetProperty("requestId").GetGuid())).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task CR_199_R_1915_R_1917_an_assignment_names_one_target_never_everyone_never_its_maker_and_never_a_day_already_begun(bool elsewhere)
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 2);
        var tomorrow = r.FirstDay.AddDays(1);
        async Task RefusedWith(object body, string key, Guid? user = null)
        {
            var answer = await _h.PostAsync(user ?? r.Org.Hr, Assignments, body, Ct);
            Assert.True((int)answer.Status is 400 or 403, answer.Body);
            Assert.Contains(key, answer.Body, StringComparison.Ordinal);
        }

        static object Rule(params object[] conditions) => new { conditions };
        var permanent = new { attribute = "employee_type", @operator = "equals", values = new[] { "permanent" } };
        await RefusedWith(Named(r, r.FirstDay, employments: r.Employment), "errors.hrm.field_journey.too_early");
        await RefusedWith(Named(r, tomorrow, employments: []), "errors.hrm.field_journey.target");
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "employees", employmentIds = new[] { r.Employment }, orgUnitId = r.Org.Place.OrgUnit, validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.target");
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "rule", rule = Rule(), validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.rule_empty");
        await RefusedWith(Named(r, tomorrow, employments: Guid.NewGuid()), "errors.hrm.field_journey.employee_unknown");
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = Guid.NewGuid(), validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.unit_unknown");
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "rule", rule = Rule(new { attribute = "employee_type", @operator = "equals", values = new[] { "nobody_here" } }), validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.nobody");

        // An HR administrator who is an employee: by name, by rule and by unit alike they cannot put themselves on a journey.
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        await RefusedWith(Named(r, tomorrow, employments: hrEmployment), "errors.hrm.field_journey.own", hrUser);
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "rule", rule = Rule(permanent), validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.own", hrUser);
        await RefusedWith(new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = r.Org.Place.OrgUnit, validFrom = Iso(tomorrow) }, "errors.hrm.field_journey.own", hrUser);

        // Two people alone, three with a second person; a line manager assigns nobody.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: [r.Employment, r.ManagerEmployment]), Ct)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: [r.Employment, r.ManagerEmployment, hrEmployment]), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ManagerUser, Assignments, Named(r, tomorrow, employments: r.Employment), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ManagerUser, $"{Assignments}?companyId={r.Org.Company}", Ct)).Status);

        // A unit covers its people on the day; the approver who joins it later is still not covered.
        var unit = await _h.PostAsync(r.Org.Hr, Assignments, new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = r.Org.Place.OrgUnit, includeSubUnits = true, validFrom = Iso(tomorrow) }, Ct);
        Assert.True(unit.Status == HttpStatusCode.Accepted, unit.Body); // everybody of the rig is in this unit: more than two
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(approver, unit.Json.GetProperty("requestId").GetGuid())).Status);
        r.ClockTo(1, "09:00");
        var people = await _h.GetAsync(r.Org.Hr, $"{Root}/journeys/people?companyId={r.Org.Company}", Ct);
        Assert.Contains(hrEmployment.ToString(), people.Body, StringComparison.Ordinal);
        await _h.LinkAsync(hrEmployment, approver, elsewhere, Ct); // the approver becomes one of the unit's employees
        people = await _h.GetAsync(r.Org.Hr, $"{Root}/journeys/people?companyId={r.Org.Company}", Ct);
        Assert.DoesNotContain(hrEmployment.ToString(), people.Body, StringComparison.Ordinal);
        Assert.Contains(r.Employment.ToString(), people.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-HRM-PRV-11")]
    [Fact]
    public async Task CR_199_R_1919_R_1920_a_journey_shows_the_stops_of_assigned_days_only_with_positions_for_an_evidence_reader_alone_and_every_look_is_recorded()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        var before = LocationRig.North(15m);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", before)).Status); // today, before the assignment
        await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment);
        r.ClockTo(1, "09:00");
        var day = r.FirstDay.AddDays(1);
        var (inside, gate, far) = (LocationRig.North(20m), LocationRig.North(31m), LocationRig.North(400m));
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", inside)).Status);
        _h.Clock.Advance(TimeSpan.FromMinutes(40));
        var (task, title) = await TaskAsync(r);
        await StartAsync(r, task, gate);
        _h.Clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("out", far, reason: "Client visit")).Status);

        // The line manager: three stops in time order with verdict, site and task; no position, cell or distance, and none to be had.
        var team = await JourneyAsync(r.ManagerUser, r.Employment, day);
        Assert.True(team.Status == HttpStatusCode.OK, team.Body);
        var stops = Stops(team);
        Assert.Equal(["punch/in/inside", "task/start/inside", "punch/out/outside"], stops.Select(s => $"{s.GetProperty("kind").GetString()}/{s.GetProperty("event").GetString()}/{s.GetProperty("result").GetString()}"));
        Assert.Equal(title, stops[1].GetProperty("taskTitle").GetString());
        Assert.False(string.IsNullOrEmpty(stops[1].GetProperty("taskNo").GetString()));
        Assert.Equal(r.Site, stops[0].GetProperty("siteId").GetGuid());
        Assert.All(stops, s => Assert.All(new[] { "latitude", "longitude", "accuracyM", "cell", "distanceM" }, p => Assert.Equal(JsonValueKind.Null, s.GetProperty(p).ValueKind)));
        Assert.All(new[] { inside, gate, far }, p => Assert.DoesNotContain(Num(p.Lat), team.Body, StringComparison.Ordinal));
        Assert.Equal("site", team.Text("precision"));
        foreach (var precision in new[] { "grid", "exact" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(r.ManagerUser, r.Employment, day, "&precision=" + precision)).Status);
        }

        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence' and fields = '{result}' and row_count = 3 and view_scope like $2",
            r.ManagerUser, $"company={r.Org.Company:D};from={Iso(day)};to={Iso(day)};employment={r.Employment:D};precision=site;view=journey"));

        // The day before the assignment stays closed to everybody, and that look is recorded too.
        var closed = await JourneyAsync(r.ManagerUser, r.Employment, r.FirstDay);
        Assert.Empty(Stops(closed));
        Assert.False(closed.Json.GetProperty("days")[0].GetProperty("assigned").GetBoolean());
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and row_count = 0 and view_scope like '%;view=journey'", r.ManagerUser));
        var range = await _h.GetAsync(r.ManagerUser, $"{Root}/journeys?employmentId={r.Employment}&from={Iso(r.FirstDay)}&to={Iso(day)}", Ct);
        Assert.Equal(3, Stops(range).Count);
        Assert.Equal([false, true], range.Json.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("assigned").GetBoolean()));

        // Somebody else's manager finds nobody; a colleague has no such view at all.
        Assert.Equal(HttpStatusCode.NotFound, (await JourneyAsync(r.BossUser, r.Employment, day)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(r.User, r.Employment, day)).Status);

        // HR: first the acceptable use, then grid cells, exact positions when asked, a purpose when the company wants one; each look recorded with it.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var refused = await JourneyAsync(hr, r.Employment, day);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.location.use_not_acknowledged", refused.Body, StringComparison.Ordinal);
        hr = await AcknowledgedHrAsync();
        var grid = await JourneyAsync(hr, r.Employment, day);
        Assert.True(grid.Status == HttpStatusCode.OK, grid.Body);
        Assert.Equal(Num(Math.Round(inside.Lat, 3)) + "," + Num(Math.Round(inside.Lon, 3)), Stops(grid)[0].GetProperty("cell").GetString());
        Assert.DoesNotContain(Num(inside.Lat), grid.Body, StringComparison.Ordinal);
        await r.SettingAsync("hrm.att.evidence_purpose_required", true);
        Assert.Contains("errors.hrm.location.purpose_required", (await JourneyAsync(hr, r.Employment, day, "&precision=exact")).Body, StringComparison.Ordinal);
        var exact = await JourneyAsync(hr, r.Employment, day, "&precision=exact&purpose=Complaint%20214");
        Assert.True(exact.Status == HttpStatusCode.OK, exact.Body);
        Assert.Equal([inside.Lat, gate.Lat, far.Lat], Stops(exact).Select(s => s.GetProperty("latitude").GetDecimal()));
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and fields = '{position}' and row_count = 3 and purpose = 'Complaint 214' and view_scope like '%precision=exact;view=journey'", hr));

        // The person: their own day with their own positions and the last day of the assignment; the day before shows that nobody was assigned.
        var mine = await _h.GetAsync(r.User, $"{Root}/my-journey?date={Iso(day)}", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.True(mine.Json.GetProperty("assigned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, mine.Json.GetProperty("assignedUntil").ValueKind);
        Assert.Equal([inside.Lat, gate.Lat, far.Lat], Stops(mine).Select(s => s.GetProperty("latitude").GetDecimal()));
        Assert.DoesNotContain(Num(Math.Round(LocationRig.Centre.Lat, 4)) + ",", mine.Body, StringComparison.Ordinal); // no site centre: names only
        var yesterday = await _h.GetAsync(r.User, $"{Root}/my-journey?date={Iso(r.FirstDay)}", Ct);
        Assert.False(yesterday.Json.GetProperty("assigned").GetBoolean());
        Assert.Empty(Stops(yesterday));

        // The people to choose from: the manager's own team; nobody for the manager above.
        var people = await _h.GetAsync(r.ManagerUser, $"{Root}/journeys/people?companyId={r.Org.Company}&date={Iso(day)}", Ct);
        Assert.Equal(r.Employment, people.Json.GetProperty("people").EnumerateArray().Single().GetProperty("employmentId").GetGuid());
        Assert.Equal(0, (await _h.GetAsync(r.BossUser, $"{Root}/journeys/people?companyId={r.Org.Company}&date={Iso(day)}", Ct)).Json.GetProperty("total").GetInt32());

        // Without the field-task licence a journey is its punches.
        var original = await fx.SetClaimAsync(_h.Code, "features", new JsonArray("platform.base", "hrm.core"), Ct);
        try
        {
            Assert.Equal(["in", "out"], Stops(await JourneyAsync(r.ManagerUser, r.Employment, day)).Select(s => s.GetProperty("event").GetString()));
        }
        finally
        {
            await fx.RestoreClaimsAsync(_h.Code, original, CancellationToken.None);
        }

        // The purge clears the positions; the stops and their verdicts stay.
        await _h.ExecAsync("update hrm.location_evidence set position = null, grid_cell = null, purged_at = now(), purge_reason = 'erasure' where employment_id = $1", Ct, r.Employment);
        var purged = Stops(await JourneyAsync(hr, r.Employment, day, "&precision=exact&purpose=Complaint%20214"));
        Assert.Equal(["inside", "inside", "outside"], purged.Select(s => s.GetProperty("result").GetString()));
        Assert.All(purged, s => Assert.Equal(JsonValueKind.Null, s.GetProperty("latitude").ValueKind));

        // An employee without a user account is covered like anybody else (nobody approved this assignment, and "no user" is not "no approver").
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, r.Employment);
        Assert.Equal(3, Stops(await JourneyAsync(r.ManagerUser, r.Employment, day)).Count);
    }

    [Fact]
    public async Task CR_199_R_1916_a_change_is_the_next_version_from_tomorrow_an_end_never_reaches_back_and_the_database_keeps_every_version()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        var first = await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment);
        var id = first.GetProperty("id").GetGuid();
        r.ClockTo(2, "09:00");
        var today = r.FirstDay.AddDays(2);

        Assert.Contains("too_early", (await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/end", new { validTo = Iso(today), rowVersion = 1 }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/change", Named(r, today.AddDays(1), rowVersion: 7, employments: r.ManagerEmployment), Ct)).Status);
        var changed = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/change", Named(r, today.AddDays(1), rowVersion: 1, employments: r.ManagerEmployment), Ct);
        Assert.True(changed.Status == HttpStatusCode.Created, changed.Body);
        Assert.Equal((id, 2), (changed.Json.GetProperty("seriesId").GetGuid(), changed.Json.GetProperty("versionNo").GetInt32()));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where id = $1 and valid_to = $2 and withdrawn_at is null", id, today.AddDays(1)));

        // The version that has not started is withdrawn when the assignment ends before it; the one that ran keeps the days it covered.
        var next = changed.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/end", new { validTo = Iso(today.AddDays(1)), rowVersion = 2 }, Ct)).Status); // no longer the newest version
        var ended = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{next}/end", new { validTo = Iso(today.AddDays(1)), rowVersion = 1 }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Equal("withdrawn", ended.Text("state"));
        var list = await _h.GetAsync(r.Org.Hr, $"{Assignments}?companyId={r.Org.Company}&includeEnded=true", Ct);
        Assert.Equal(["withdrawn", "active"], list.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("state").GetString()));
        r.ClockTo(3, "09:00");
        Assert.Empty((await _h.GetAsync(r.Org.Hr, $"{Assignments}?companyId={r.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.True((await JourneyAsync(r.ManagerUser, r.Employment, today)).Json.GetProperty("days")[0].GetProperty("assigned").GetBoolean());
        Assert.False((await JourneyAsync(r.ManagerUser, r.Employment, today.AddDays(1))).Json.GetProperty("days")[0].GetProperty("assigned").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/end", new { validTo = Iso(today.AddDays(5)), rowVersion = 2 }, Ct)).Status);

        // Somebody covered neither changes nor ends the assignment that covers them.
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        var theirs = (await AssignedAsync(r, today.AddDays(2), hrEmployment)).GetProperty("id").GetGuid();
        Assert.Contains("errors.hrm.field_journey.own", (await _h.PostAsync(hrUser, $"{Assignments}/{theirs}/end", new { validTo = Iso(today.AddDays(3)), rowVersion = 1 }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.field_journey.own", (await _h.PostAsync(hrUser, $"{Assignments}/{theirs}/change", Named(r, today.AddDays(2), rowVersion: 1, employments: r.Employment), Ct)).Body, StringComparison.Ordinal);

        // The database: never deleted, never rewritten, an end never moved later, never approved by its maker, never two versions on one day; the people named are append-only.
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("delete from hrm.field_journeys where id = $1", theirs)).ConstraintName);
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("update hrm.field_journeys set valid_from = valid_from - 30 where id = $1", theirs)).ConstraintName);
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("update hrm.field_journeys set valid_to = null where id = $1", id)).ConstraintName);
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("update hrm.field_journeys set approved_by = $2, approved_at = now() where id = $1", theirs, hrUser)).ConstraintName);
        Assert.Equal("ck_field_journeys_approval", (await RefusedAsync("""
            insert into hrm.field_journeys (id, company_id, series_id, version_no, target_kind, people_count, approved_by, approved_at, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $1, 1, 'employees', 1, $3, now(), current_date, now(), $3, now(), $3)
            """, Guid.NewGuid(), r.Org.Company, hrUser)).ConstraintName);
        Assert.Equal("ex_field_journeys_series_id", (await RefusedAsync("""
            insert into hrm.field_journeys (id, company_id, series_id, version_no, target_kind, people_count, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 9, 'employees', 1, $4, now(), $5, now(), $5)
            """, Guid.NewGuid(), r.Org.Company, theirs, today.AddDays(4), hrUser)).ConstraintName);
        Assert.Equal("ER001", (await RefusedAsync("update hrm.field_journey_members set employment_id = $2 where journey_id = $1", theirs, r.Employment)).SqlState);
    }

    [Fact]
    public async Task CR_199_R_1921_a_view_is_one_person_at_most_31_days_and_5000_stops()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment);
        r.ClockTo(1, "08:00");
        var day = r.FirstDay.AddDays(1);
        Assert.Contains("employment_required", (await _h.GetAsync(r.ManagerUser, $"{Root}/journeys?date={Iso(day)}", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("range_too_long", (await _h.GetAsync(r.ManagerUser, $"{Root}/journeys?employmentId={r.Employment}&from={Iso(day.AddDays(-31))}&to={Iso(day)}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.ManagerUser, $"{Root}/journeys?employmentId={r.Employment}&from={Iso(day.AddDays(-30))}&to={Iso(day)}", Ct)).Status);

        await _h.ExecAsync("""
            insert into hrm.location_evidence (id, company_id, event_id, event_date, employment_id, captured_at, received_at, location_status, result, network_status, risk_flags, subject_kind, task_id,
                task_event_kind, created_at, created_by)
            select gen_random_uuid(), $1, gen_random_uuid(), $2, $3, $4 + make_interval(secs => g), $4, 'unavailable', 'location_unavailable', 'online', '{}'::jsonb, 'task_event', gen_random_uuid(),
                'progress', $4, $5 from generate_series(1, 5001) g
            """, Ct, r.Org.Company, day, r.Employment, _h.Clock.UtcNow, r.Org.Hr);
        var cut = await JourneyAsync(r.ManagerUser, r.Employment, day);
        Assert.Equal((5000, true), (Stops(cut).Count, cut.Json.GetProperty("truncated").GetBoolean()));
    }

    [Trait("Requirement", "FR-HRM-ATT-46")]
    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task CR_199_PRV_02_no_position_of_a_journey_reaches_a_log_line_an_event_or_the_change_log()
    {
        // Digits no other test uses.
        var at = (Lat: LocationRig.North(37m).Lat, Lon: LocationRig.Centre.Lon + 0.000217m);
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C", reason: false));
        await AllowAloneAsync(r, 5);
        await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment);
        r.ClockTo(1, "09:00");
        var day = r.FirstDay.AddDays(1);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", at)).Status);
        var hr = await AcknowledgedHrAsync();
        var before = LocationLogs.Instance.Lines.Count;
        var exact = await JourneyAsync(hr, r.Employment, day, "&precision=exact");
        Assert.Contains(Num(at.Lat), exact.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await JourneyAsync(hr, r.Employment, day)).Status);
        Assert.Equal(HttpStatusCode.OK, (await JourneyAsync(r.ManagerUser, r.Employment, day)).Status);
        Assert.Contains(Num(at.Lat), (await _h.GetAsync(r.User, $"{Root}/my-journey", Ct)).Body, StringComparison.Ordinal);

        var lines = LocationLogs.Instance.Lines.ToArray();
        Assert.True(lines.Length > before, "the host logged nothing: the capture is not attached");
        string[] secrets = [Num(at.Lat), Num(at.Lon), at.Lat.ToString("0.####", CultureInfo.InvariantCulture), at.Lon.ToString("0.####", CultureInfo.InvariantCulture)];
        Assert.DoesNotContain(lines, l => secrets.Any(x => l.Contains(x, StringComparison.Ordinal)));
        foreach (var secret in new[] { Num(at.Lat), Num(at.Lon) })
        {
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where payload::text like '%' || $1 || '%'", secret));
            Assert.Equal(0L, await CountAsync("select count(*) from aud.change_log where changes::text like '%' || $1 || '%'", secret));
            Assert.Equal(0L, await CountAsync("select count(*) from aud.access_log where coalesce(view_scope, '') || coalesce(purpose, '') like '%' || $1 || '%'", secret));
        }
    }
}
