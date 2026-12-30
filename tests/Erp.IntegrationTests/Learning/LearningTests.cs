#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Contracts.Learning;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Learning;

/// <summary>
/// Learning of slice S1.50a through the real API pipeline, the real access engine, the real workflow engine and a real PostgreSQL: FR-HRM-LND-01 (the
/// catalogue), FR-HRM-LND-02 (sessions, capacity and the waitlist that promotes in order, prerequisites, the unit's budget and the extra HR step, cancelling
/// a session tells the enrolled), FR-HRM-LND-03 (results make append-only learning records; corrections are new rows), GHR-09 (a manager nominates inside
/// the data scope, an employee does not manage sessions) and FR-XM-32 (nobody approves their own enrolment). Company dates come from the Asia/Karachi
/// harness clock.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LearningTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Learning = "/api/hrm/learning";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Hr, Guid Approver, Guid Approver2, Guid Admin);

    /// <summary>A company with an HR user (everything of HR), two HR administrators (the route's approvers), and a tenant administrator.</summary>
    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var hr = await _h.UserAsync(Ct);
        var every = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var approver2 = await _h.UserAsync(Ct, null, "hr_admin");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        return new Org(company, await _h.PlaceAsync(company, Ct), hr, approver, approver2, admin);
    }

    private async Task<(Guid Employment, Guid User)> HireAsync(Org o, Guid? manager = null, string role = "employee", (Guid OrgUnit, Guid Branch)? place = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var where = place ?? o.Place;
        var answer = await _h.PostAsync(o.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = o.Company, employeeType = "permanent", joiningDate = Iso(Today.AddYears(-1)),
            assignment = new { orgUnitId = where.OrgUnit, branchId = where.Branch, title = "Officer", managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var employment = answer.Json.GetProperty("id").GetGuid();
        var user = await _h.UserAsync(Ct, null, role);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        return (employment, user);
    }

    private async Task<Guid> CourseAsync(Org o, string? code = null, decimal? cost = 0m, string[]? prerequisites = null, string delivery = "classroom", decimal? hours = 8m)
    {
        var created = await _h.PostAsync(o.Hr, "/api/hrm/courses", new
        {
            companyId = o.Company, code = code ?? Code("CRS"), nameI18n = new { en = "Course", ur = "کورس" }, delivery, provider = "Academy", durationHours = hours, costPerParticipant = cost, currencyCode = "PKR",
            prerequisiteCodes = prerequisites, competencies = new[] { "leadership" }, url = delivery == "online" ? "https://learn.example.com/c" : null, isActive = true,
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        return created.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> SessionAsync(Org o, Guid course, int? capacity, int startInDays = 5, bool open = true)
    {
        var start = _h.Clock.UtcNow.AddDays(startInDays);
        var made = await _h.PostAsync(o.Hr, Learning + "/sessions", new { courseId = course, startAt = start, endAt = start.AddHours(8), venue = "Hall 1", trainer = "Ms Trainer", capacity }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        if (open)
        {
            var opened = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{id}/open", new { }, Ct);
            Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        }

        return id;
    }

    private async Task<Answer> AskAsync(Guid user, Guid session, Guid? employment = null) =>
        await _h.PostAsync(user, Learning + "/enrolments", new { sessionId = session, employmentId = employment }, Ct);

    private Task<Guid> TaskOfAsync(Answer asked) =>
        _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());

    private async Task<Answer> ApproveAsync(Guid approver, Answer asked)
    {
        var done = await _h.PostAsync(approver, $"/api/wf/tasks/{await TaskOfAsync(asked)}/approve", new { comment = "ok" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        return done;
    }

    /// <summary>Asks for a seat as the person and approves it as HR.</summary>
    private async Task<Guid> EnrolAsync(Org o, Guid session, Guid user)
    {
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // the harness clock stands still: the waitlist is in the order of approval, so each approval is a second later
        var asked = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        await ApproveAsync(o.Approver, asked);
        return asked.Json.GetProperty("id").GetGuid();
    }

    private Task<string> StatusAsync(Guid enrolment) => _h.ScalarAsync<string>("select status from hrm.session_enrollments where id = $1", Ct, enrolment);

    private Task<long> CountAsync(string sql, params object?[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    // ------------------------------------------------------------------ FR-HRM-LND-01, LND-02: catalogue and sessions

    [Fact]
    public async Task FR_HRM_LND_01_the_catalogue_lists_courses_with_open_sessions_and_seats_and_a_planned_session_is_hidden_from_employees()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var course = await CourseAsync(o, delivery: "online");
        var planned = await SessionAsync(o, course, 5, open: false);
        var open = await SessionAsync(o, course, 5, 9);

        var seen = await _h.GetAsync(user, Learning + "/catalogue", Ct);
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        var item = seen.Json.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == course);
        Assert.Equal("online", item.GetProperty("delivery").GetString());
        Assert.Equal("https://learn.example.com/c", item.GetProperty("url").GetString());
        Assert.Equal(["leadership"], item.GetProperty("competencies").EnumerateArray().Select(x => x.GetString()));
        var sessions = item.GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal([open], sessions.Select(s => s.GetProperty("id").GetGuid()));
        Assert.Equal(5, sessions[0].GetProperty("seatsLeft").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Learning}/sessions/{planned}", Ct)).Status);

        var hr = await _h.GetAsync(o.Hr, Learning + "/catalogue", Ct);
        Assert.Equal(2, hr.Json.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == course).GetProperty("sessions").GetArrayLength());
    }

    [Fact]
    public async Task GHR_09_an_employee_cannot_schedule_open_or_cancel_sessions_and_a_session_needs_a_valid_period_and_capacity()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var course = await CourseAsync(o);
        var start = _h.Clock.UtcNow.AddDays(3);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, Learning + "/sessions", new { courseId = course, startAt = start, endAt = start.AddHours(2), capacity = 3 }, Ct)).Status);
        var session = await SessionAsync(o, course, 3, open: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"{Learning}/sessions/{session}/open", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"{Learning}/sessions/{session}/cancel", new { reason = "x" }, Ct)).Status);
        var bad = await _h.PostAsync(o.Hr, Learning + "/sessions", new { courseId = course, startAt = start, endAt = start.AddHours(-1), capacity = 0 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.hrm.learning.period_invalid", bad.Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.learning.capacity_invalid", bad.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_LND_02_capacity_3_with_5_approved_gives_2_on_the_waitlist_and_a_withdrawal_promotes_the_first_and_tells_them()
    {
        var o = await OrgAsync();
        var course = await CourseAsync(o);
        var session = await SessionAsync(o, course, 3);
        var people = new List<(Guid Employment, Guid User, Guid Enrolment)>();
        for (var i = 0; i < 5; i++)
        {
            var (employment, user) = await HireAsync(o);
            people.Add((employment, user, await EnrolAsync(o, session, user)));
        }

        Assert.Equal(["enrolled", "enrolled", "enrolled", "waitlisted", "waitlisted"], [.. await Task.WhenAll(people.Select(p => StatusAsync(p.Enrolment)))]);
        var detail = await _h.GetAsync(o.Hr, $"{Learning}/sessions/{session}", Ct);
        Assert.Equal(0, detail.Json.GetProperty("session").GetProperty("seatsLeft").GetInt32());
        Assert.Equal(2, detail.Json.GetProperty("session").GetProperty("waitlisted").GetInt32());
        Assert.Equal([1, 2], detail.Json.GetProperty("roster").EnumerateArray().Where(r => r.GetProperty("status").GetString() == "waitlisted").Select(r => r.GetProperty("waitlistPosition").GetInt32()));
        Assert.Equal(3, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.training.enrolment_confirmed' and aggregate_id = $1", session));

        // The person in seat 1 withdraws: the first on the waitlist (the one approved before the other) gets the seat, and only that one.
        var out1 = await _h.PostAsync(people[0].User, $"{Learning}/enrolments/{people[0].Enrolment}/withdraw", new { }, Ct);
        Assert.True(out1.Status == HttpStatusCode.OK, out1.Body);
        Assert.Equal("withdrawn", await StatusAsync(people[0].Enrolment));
        Assert.Equal("enrolled", await StatusAsync(people[3].Enrolment));
        Assert.Equal("waitlisted", await StatusAsync(people[4].Enrolment));
        Assert.Equal(1, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.training.waitlist_promoted' and aggregate_id = $1", session));
        Assert.Equal(people[3].User, await _h.ScalarAsync<Guid>("select (payload->>'employee_user_id')::uuid from hrm.outbox_messages where event_type = 'hrm.training.waitlist_promoted' and aggregate_id = $1", Ct, session));

        // A larger capacity frees seats for the rest of the waitlist.
        var detail2 = await _h.GetAsync(o.Hr, $"{Learning}/sessions/{session}", Ct);
        var rowVersion = detail2.Json.GetProperty("session").GetProperty("rowVersion").GetInt64();
        var start = _h.Clock.UtcNow.AddDays(5);
        var more = await _h.PutAsync(o.Hr, $"{Learning}/sessions/{session}", new { startAt = start, endAt = start.AddHours(8), venue = "Hall 2", capacity = 4, rowVersion }, Ct);
        Assert.True(more.Status == HttpStatusCode.OK, more.Body);
        Assert.Equal("enrolled", await StatusAsync(people[4].Enrolment));
        var shrink = await _h.PutAsync(o.Hr, $"{Learning}/sessions/{session}", new { startAt = start, endAt = start.AddHours(8), capacity = 2 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, shrink.Status);
        Assert.Contains("errors.hrm.learning.capacity_below_seats", shrink.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_LND_02_the_same_person_cannot_hold_two_requests_and_a_withdrawn_person_asks_again_on_the_same_row()
    {
        var o = await OrgAsync();
        var course = await CourseAsync(o);
        var session = await SessionAsync(o, course, 5);
        var (_, user) = await HireAsync(o);
        var asked = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var again = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Contains("errors.hrm.learning.already_enrolled", again.Body, StringComparison.Ordinal);
        // A request waiting for a decision is withdrawn through the approval, not here.
        var enrolment = asked.Json.GetProperty("id").GetGuid();
        var useWf = await _h.PostAsync(user, $"{Learning}/enrolments/{enrolment}/withdraw", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, useWf.Status);
        Assert.Contains("errors.hrm.learning.use_withdraw", useWf.Body, StringComparison.Ordinal);
        var rejected = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await TaskOfAsync(asked)}/reject", new { comment = "no" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("withdrawn", await StatusAsync(enrolment));
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select end_reason from hrm.session_enrollments where id = $1", Ct, enrolment));
        var second = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Accepted, second.Status);
        Assert.Equal(enrolment, second.Json.GetProperty("id").GetGuid());
        Assert.Equal(1, await CountAsync("select count(*) from hrm.session_enrollments where session_id = $1", session));
    }

    // ------------------------------------------------------------------ prerequisites

    [Fact]
    public async Task FR_HRM_LND_02_a_missing_prerequisite_refuses_the_enrolment_and_a_completed_external_record_satisfies_it()
    {
        var o = await OrgAsync();
        var basic = Code("BAS");
        await CourseAsync(o, basic);
        var advanced = await CourseAsync(o, prerequisites: [basic]);
        var session = await SessionAsync(o, advanced, 5);
        var (employment, user) = await HireAsync(o);
        var check = await _h.GetAsync(user, $"{Learning}/sessions/{session}/enrolment-check", Ct);
        Assert.True(check.Status == HttpStatusCode.OK, check.Body);
        Assert.False(check.Json.GetProperty("allowed").GetBoolean());
        Assert.Equal([basic], check.Json.GetProperty("missingPrerequisites").EnumerateArray().Select(x => x.GetString()));
        var refused = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.learning.prerequisites_missing", refused.Body, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("select count(*) from hrm.session_enrollments where session_id = $1", session));

        var basicId = await _h.ScalarAsync<Guid>("select id from hrm.courses where company_id = $1 and lower(code) = lower($2)", Ct, o.Company, basic);
        var entered = await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = employment, courseId = basicId, title = "Basic course", completedOn = Iso(Today.AddDays(-30)), hours = 8, outcome = "passed", score = 91 }, Ct);
        Assert.Equal(HttpStatusCode.Created, entered.Status);
        var ok = await AskAsync(user, session);
        Assert.Equal(HttpStatusCode.Accepted, ok.Status);

        // A failed prerequisite does not count: correcting the record to failed takes it back.
        var failedIt = await _h.PostAsync(o.Hr, $"{Learning}/records/{entered.Json.GetProperty("id").GetGuid()}/correct", new { title = "Basic course", completedOn = Iso(Today.AddDays(-30)), hours = 8, outcome = "failed", score = 20 }, Ct);
        Assert.Equal(HttpStatusCode.Created, failedIt.Status);
        var (_, other) = await HireAsync(o);
        Assert.Equal(HttpStatusCode.Conflict, (await AskAsync(other, session)).Status);
    }

    // ------------------------------------------------------------------ budget

    [Fact]
    public async Task FR_HRM_LND_02_an_enrolment_over_the_units_budget_is_flagged_and_goes_to_the_hr_step_after_the_manager_while_other_units_are_not_counted()
    {
        var o = await OrgAsync();
        var set = await _h.PutAsync(o.Admin, "/api/cfg/settings/hrm.lnd.budget_per_unit", new { layer = "company", scopeId = o.Company, value = 1000, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var course = await CourseAsync(o, cost: 600m);
        var session = await SessionAsync(o, course, 10);
        var (_, first) = await HireAsync(o);
        var (_, second) = await HireAsync(o);
        var elsewhere = await _h.PlaceAsync(o.Company, Ct);
        var (_, third) = await HireAsync(o, place: elsewhere);

        var a = await AskAsync(first, session);
        Assert.Equal(HttpStatusCode.Accepted, a.Status);
        Assert.False(a.Json.GetProperty("overBudget").GetBoolean()); // 600 of 1,000
        await ApproveAsync(o.Approver, a);
        Assert.Equal("enrolled", await StatusAsync(a.Json.GetProperty("id").GetGuid()));

        var check = await _h.GetAsync(second, $"{Learning}/sessions/{session}/enrolment-check", Ct);
        Assert.True(check.Json.GetProperty("overBudget").GetBoolean());
        Assert.Equal(600m, check.Json.GetProperty("committed").GetDecimal());
        var b = await AskAsync(second, session);
        Assert.True(b.Json.GetProperty("overBudget").GetBoolean()); // 600 + 600 over 1,000
        var step1 = await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, b.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal("manager", step1);
        await ApproveAsync(o.Approver, b);
        Assert.Equal("nominated", await StatusAsync(b.Json.GetProperty("id").GetGuid())); // still waiting: the HR budget step is open
        var step2 = await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, b.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal("hr_budget", step2);
        await ApproveAsync(o.Approver2, b);
        Assert.Equal("enrolled", await StatusAsync(b.Json.GetProperty("id").GetGuid()));

        var c = await AskAsync(third, session); // another unit: its own 1,000
        Assert.False(c.Json.GetProperty("overBudget").GetBoolean());
    }

    // ------------------------------------------------------------------ nomination, scope, FR-XM-32

    [Fact]
    public async Task GHR_09_FR_XM_32_a_manager_nominates_a_report_and_records_who_nominated_nobody_approves_their_own_enrolment_and_the_scope_holds()
    {
        var o = await OrgAsync();
        var (managerEmployment, manager) = await HireAsync(o, role: "line_manager");
        var (report, reportUser) = await HireAsync(o, managerEmployment);
        var (stranger, strangerUser) = await HireAsync(o);
        var course = await CourseAsync(o);
        var session = await SessionAsync(o, course, 5);

        // The manager nominates the report; the employee's own manager step is the route's first step, so the manager cannot approve (requester).
        var nominated = await AskAsync(manager, session, report);
        Assert.Equal(HttpStatusCode.Accepted, nominated.Status);
        var enrolment = nominated.Json.GetProperty("id").GetGuid();
        Assert.Equal(manager, await _h.ScalarAsync<Guid>("select nominated_by from hrm.session_enrollments where id = $1", Ct, enrolment));
        var task = await TaskOfAsync(nominated);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(manager, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(reportUser, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        await ApproveAsync(o.Approver, nominated);
        Assert.Equal("enrolled", await StatusAsync(enrolment));

        // Outside the data scope nothing is confirmed to exist.
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(manager, session, stranger)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(reportUser, session, stranger)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reportUser, $"{Learning}/my?employmentId={stranger}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(strangerUser, $"{Learning}/enrolments/{enrolment}/withdraw", new { }, Ct)).Status);

        // The employee sees only themselves on a roster; the manager sees the team; HR sees everyone.
        var mine = await _h.GetAsync(reportUser, $"{Learning}/sessions/{session}", Ct);
        Assert.Single(mine.Json.GetProperty("roster").EnumerateArray());
        var team = await _h.GetAsync(manager, Learning + "/team", Ct);
        Assert.True(team.Status == HttpStatusCode.OK, team.Body);
        Assert.Equal([report], team.Json.GetProperty("enrolments").EnumerateArray().Select(e => e.GetProperty("employmentId").GetGuid()));
        var own = await _h.GetAsync(reportUser, Learning + "/my", Ct);
        Assert.Equal(report, own.Json.GetProperty("employmentId").GetGuid());
        Assert.Single(own.Json.GetProperty("enrolments").EnumerateArray());
    }

    // ------------------------------------------------------------------ cancel

    [Fact]
    public async Task FR_HRM_LND_02_cancelling_a_session_withdraws_everyone_tells_each_person_and_a_waiting_approval_no_longer_blocks_anyone()
    {
        var o = await OrgAsync();
        var course = await CourseAsync(o);
        var session = await SessionAsync(o, course, 1);
        var (_, a) = await HireAsync(o);
        var (_, b) = await HireAsync(o);
        var (_, c) = await HireAsync(o);
        var enrolled = await EnrolAsync(o, session, a);
        var waiting = await EnrolAsync(o, session, b);
        var pending = await AskAsync(c, session);
        Assert.Equal(["enrolled", "waitlisted"], [await StatusAsync(enrolled), await StatusAsync(waiting)]);

        var noReason = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/cancel", new { reason = " " }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        var cancelled = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/cancel", new { reason = "trainer is ill" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal(3, cancelled.Json.GetProperty("notified").GetInt32());
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.course_sessions where id = $1", Ct, session));
        Assert.Equal(3, await CountAsync("select count(*) from hrm.session_enrollments where session_id = $1 and status = 'withdrawn' and end_reason = 'session_cancelled'", session));
        Assert.Equal(3, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.training.session_cancelled' and aggregate_id = $1", session));
        Assert.Equal("trainer is ill", await _h.ScalarAsync<string>("select payload->>'reason' from hrm.outbox_messages where event_type = 'hrm.training.session_cancelled' and aggregate_id = $1 limit 1", Ct, session));

        // The approver still decides the waiting request: the decision goes through and changes nothing.
        var late = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await TaskOfAsync(pending)}/approve", new { comment = "late" }, Ct);
        Assert.True(late.Status == HttpStatusCode.OK, late.Body);
        Assert.Equal("withdrawn", await StatusAsync(pending.Json.GetProperty("id").GetGuid()));
        var again = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/cancel", new { reason = "again" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await AskAsync(a, session)).Status); // a cancelled session takes no request
    }

    // ------------------------------------------------------------------ results and the learning record

    [Fact]
    public async Task FR_HRM_LND_03_results_write_append_only_learning_records_with_a_certificate_and_a_correction_is_a_new_row()
    {
        var o = await OrgAsync();
        var course = await CourseAsync(o, hours: 6m);
        var session = await SessionAsync(o, course, 5, 2);
        var (e1, u1) = await HireAsync(o);
        var (_, u2) = await HireAsync(o);
        var (_, u3) = await HireAsync(o);
        var en1 = await EnrolAsync(o, session, u1);
        var en2 = await EnrolAsync(o, session, u2);
        var en3 = await EnrolAsync(o, session, u3);

        // Results come only once the session has begun, and for everyone who holds a seat.
        var tooEarly = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/results", new { results = new[] { new { enrolmentId = en1, outcome = "passed" } } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, tooEarly.Status);
        _h.Clock.Advance(TimeSpan.FromDays(3));

        // A certificate is uploaded for the person first (owner: the employment).
        var certificate = await UploadAsync(o.Hr, e1, "certificate-" + Code("C"));
        var partial = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/results", new { results = new[] { new { enrolmentId = en1, outcome = "passed" } } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, partial.Status);
        Assert.Contains("errors.hrm.learning.participants_missing", partial.Body, StringComparison.Ordinal);
        var bad = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/results", new { results = new[] { new { enrolmentId = en1, outcome = "great", attendancePct = 2 } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        var recorded = await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/results", new
        {
            results = new object[]
            {
                new { enrolmentId = en1, outcome = "passed", attendancePct = 1, score = 88, result = "Distinction", certificateFileId = certificate, expiresOn = Iso(Today.AddYears(2)), feedback = new { rating = 5, comment = "Useful" } },
                new { enrolmentId = en2, outcome = "failed", attendancePct = 0.9, score = 40 },
                new { enrolmentId = en3, outcome = "no_show" },
            },
        }, Ct);
        Assert.True(recorded.Status == HttpStatusCode.OK, recorded.Body);
        Assert.Equal(2, recorded.Json.GetProperty("recorded").GetInt32());
        Assert.Equal(["completed", "failed", "no_show"], [await StatusAsync(en1), await StatusAsync(en2), await StatusAsync(en3)]);
        Assert.Equal("completed", await _h.ScalarAsync<string>("select status from hrm.course_sessions where id = $1", Ct, session));

        // Two records (the person who did not come has none): hours from the course, the company's date, the certificate and the score.
        Assert.Equal(2, await CountAsync("select count(*) from hrm.learning_records where company_id = $1 and enrollment_id in ($2, $3, $4)", o.Company, en1, en2, en3));
        var record = await _h.ScalarAsync<Guid>("select id from hrm.learning_records where enrollment_id = $1", Ct, en1);
        Assert.Equal(6m, await _h.ScalarAsync<decimal>("select hours from hrm.learning_records where id = $1", Ct, record));
        Assert.Equal(certificate, await _h.ScalarAsync<Guid>("select certificate_file_id from hrm.learning_records where id = $1", Ct, record));
        Assert.Equal(Today.AddYears(2), await _h.ScalarAsync<DateOnly>("select expires_on from hrm.learning_records where id = $1", Ct, record));
        Assert.Equal("session", await _h.ScalarAsync<string>("select source from hrm.learning_records where id = $1", Ct, record));
        Assert.Equal(5, await _h.ScalarAsync<int>("select (feedback->>'rating')::int from hrm.learning_records where id = $1", Ct, record));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Learning}/sessions/{session}/results", new { results = new[] { new { enrolmentId = en1, outcome = "passed" } } }, Ct)).Status); // recorded once

        // My learning shows the record and the enrolment; an employee cannot enter or correct records.
        var mine = await _h.GetAsync(u1, Learning + "/my", Ct);
        Assert.Single(mine.Json.GetProperty("records").EnumerateArray());
        Assert.False(mine.Json.GetProperty("canRecord").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(u1, $"{Learning}/records/{record}/correct", new { title = "x", completedOn = Iso(Today), outcome = "passed" }, Ct)).Status);

        // A record is never changed or deleted (database rule); a correction is a new row that names the one it replaces, once.
        await Refused("update hrm.learning_records set title = 'x' where id = $1", record);
        await Refused("delete from hrm.learning_records where id = $1", record);
        var corrected = await _h.PostAsync(o.Hr, $"{Learning}/records/{record}/correct", new { title = "Course (corrected)", completedOn = Iso(Today), hours = 7, outcome = "passed", score = 90, certificateFileId = certificate }, Ct);
        Assert.True(corrected.Status == HttpStatusCode.Created, corrected.Body);
        Assert.Equal(record, corrected.Json.GetProperty("correctsRecordId").GetGuid());
        Assert.Equal("correction", await _h.ScalarAsync<string>("select source from hrm.learning_records where id = $1", Ct, corrected.Json.GetProperty("id").GetGuid()));
        var twice = await _h.PostAsync(o.Hr, $"{Learning}/records/{record}/correct", new { title = "again", completedOn = Iso(Today), outcome = "passed" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, twice.Status);
        await Refused("insert into hrm.learning_records (id, company_id, employment_id, title, completed_on, corrects_record_id, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, gen_random_uuid(), 't', current_date, $2, now(), gen_random_uuid(), now(), gen_random_uuid(), 1)", o.Company, record);
        var after = await _h.GetAsync(u1, Learning + "/my", Ct);
        var rows = after.Json.GetProperty("records").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.True(rows.Single(r => r.GetProperty("id").GetGuid() == record).GetProperty("replaced").GetBoolean());
    }

    [Fact]
    public async Task FR_HRM_LND_03_an_external_record_needs_a_title_a_past_date_and_a_known_file_and_the_permission_is_inside_the_scope()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        var (_, manager) = await HireAsync(o, role: "line_manager");
        var missing = await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = employment, completedOn = Iso(Today.AddDays(5)), outcome = "great" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missing.Status);
        Assert.Contains("title", missing.Body, StringComparison.Ordinal);
        Assert.Contains("completedOn", missing.Body, StringComparison.Ordinal);
        var unknownFile = await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = employment, title = "External", completedOn = Iso(Today), certificateFileId = Guid.NewGuid() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, unknownFile.Status);
        var file = await UploadAsync(o.Hr, employment, "ext-" + Code("E"));
        var ok = await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = employment, title = "External safety course", completedOn = Iso(Today.AddDays(-1)), hours = 4, certificateFileId = file, expiresOn = Iso(Today.AddYears(1)) }, Ct);
        Assert.True(ok.Status == HttpStatusCode.Created, ok.Body);
        Assert.Equal("external", await _h.ScalarAsync<string>("select source from hrm.learning_records where id = $1", Ct, ok.Json.GetProperty("id").GetGuid()));
        Assert.Equal("completed", await _h.ScalarAsync<string>("select outcome from hrm.learning_records where id = $1", Ct, ok.Json.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, Learning + "/records", new { employmentId = employment, title = "Mine", completedOn = Iso(Today) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(manager, Learning + "/records", new { employmentId = employment, title = "Not my team", completedOn = Iso(Today) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = Guid.NewGuid(), title = "Nobody", completedOn = Iso(Today) }, Ct)).Status);
    }

    /// <summary>B163 (G34, R-3873): with the shipped roles a manager nominates somebody of the team who never had a seat or a record and enters their outside certificate; not for another team, and nobody for themselves. HR has the company.</summary>
    [Fact]
    public async Task G34_FR_HRM_LND_02_FR_HRM_LND_03_GHR_09_a_manager_nominates_anybody_of_the_team_and_enters_their_outside_certificate_and_nobody_of_another_team()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (managerEmployment, manager) = await HireAsync(o, role: "line_manager");
        var (e1, _) = await HireAsync(o, managerEmployment);
        var (stranger, _) = await HireAsync(o);
        var session = await SessionAsync(o, await CourseAsync(o), 5);

        // The picker of the page: what a manager finds is the team; HR finds everybody.
        async Task<List<Guid>> FoundAsync(Guid user) => [.. (await _h.GetAsync(user, $"/api/hrm/employee-list?companyId={o.Company}&status=active&limit=50", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
        var team = await FoundAsync(manager);
        Assert.Contains(e1, team);
        Assert.DoesNotContain(stranger, team);
        Assert.Contains(stranger, await FoundAsync(hr));

        var nominated = await AskAsync(manager, session, e1);
        Assert.True(nominated.Status == HttpStatusCode.Accepted, nominated.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(manager, session, stranger)).Status);

        object Certificate(Guid employment) => new { employmentId = employment, title = "First aid", completedOn = Iso(Today.AddDays(-20)), hours = 8 };
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(manager, Learning + "/records", Certificate(e1), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(manager, Learning + "/records", Certificate(stranger), Ct)).Status);
        var own = await _h.PostAsync(manager, Learning + "/records", Certificate(managerEmployment), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Contains("errors.hrm.learning.own_record", own.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, Learning + "/records", Certificate(stranger), Ct)).Status);
    }

    /// <summary>B164 (G34, R-3874): the participant says what they thought once the session is over; who runs the courses reads it with the name, a line manager, a list, an export field and the change log do not.</summary>
    [Fact]
    public async Task G34_FR_HRM_LND_03_the_participant_gives_feedback_after_the_session_and_only_HR_reads_it()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (managerEmployment, manager) = await HireAsync(o, role: "line_manager");
        var (e1, user) = await HireAsync(o, managerEmployment);
        var (_, other) = await HireAsync(o, managerEmployment);
        var session = await SessionAsync(o, await CourseAsync(o), 5, 2);
        var seat = await EnrolManagedAsync(o, session, user, manager);
        string At(Guid enrolment) => $"{Learning}/enrolments/{enrolment}/feedback";
        var words = "Clear and useful " + Code("F");

        async Task<JsonElement> SeatAsync(Guid who) => (await _h.GetAsync(who, Learning + "/my", Ct)).Json.GetProperty("enrolments").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == seat);
        Assert.False((await SeatAsync(user)).GetProperty("canGiveFeedback").GetBoolean());
        var early = await _h.PostAsync(user, At(seat), new { rating = 4 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Contains("errors.hrm.learning.feedback_not_open", early.Body, StringComparison.Ordinal);

        _h.Clock.Advance(TimeSpan.FromDays(3));
        Assert.True((await SeatAsync(user)).GetProperty("canGiveFeedback").GetBoolean());
        Assert.Contains("rating", (await _h.PostAsync(user, At(seat), new { comment = "no stars" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, At(seat), new { rating = 6 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, At(seat), new { rating = 5, comment = new string('x', 2001) }, Ct)).Status);
        foreach (var somebody in new[] { other, manager, hr })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(somebody, At(seat), new { rating = 1 }, Ct)).Status); // nobody speaks for somebody else
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, At(seat), new { rating = 3 }, Ct)).Status);
        var given = await _h.PostAsync(user, At(seat), new { rating = 5, comment = $"  {words} " }, Ct); // may be sent again
        Assert.True(given.Status == HttpStatusCode.OK, given.Body);
        Assert.Equal((5, words), (given.Json.GetProperty("feedback").GetProperty("rating").GetInt32(), given.Json.GetProperty("feedback").GetProperty("comment").GetString()));
        Assert.Equal(5, (await SeatAsync(user)).GetProperty("feedback").GetProperty("rating").GetInt32());

        // HR records the results; what the participant said stays, on the seat and in the learning record.
        // Neither do the results replace it when they bring one (R-3884).
        var results = await _h.PostAsync(hr, $"{Learning}/sessions/{session}/results", new { results = new[] { new { enrolmentId = seat, outcome = "passed", attendancePct = 1, feedback = new { rating = 1, comment = "Somebody else's words" } } } }, Ct);
        Assert.True(results.Status == HttpStatusCode.OK, results.Body);
        var roster = await _h.GetAsync(hr, $"{Learning}/sessions/{session}", Ct);
        Assert.Contains(words, roster.Body, StringComparison.Ordinal);
        Assert.Equal(5, (await SeatAsync(user)).GetProperty("feedback").GetProperty("rating").GetInt32());
        Assert.Equal("5", await _h.ScalarAsync<string>("select feedback->>'rating' from hrm.learning_records where enrollment_id = $1", Ct, seat));
        Web.WebAnswers.Same("session-roster-feedback", roster.Json, "status");
        Web.WebAnswers.Same("my-learning-feedback", (await SeatAsync(user)), "status");

        // The line manager sees the seat and not the words, wherever they look; nor do the lists and the change log of anybody.
        foreach (var url in new[] { $"{Learning}/sessions/{session}", $"{Learning}/team", $"/api/hrm/session-enrollments/{seat}", $"/api/hrm/learning-records?limit=200", $"/api/hrm/session-enrollments?limit=200" })
        {
            Assert.DoesNotContain(words, (await _h.GetAsync(manager, url, Ct)).Body, StringComparison.Ordinal);
        }

        foreach (var url in new[] { $"/api/hrm/session-enrollments/{seat}", "/api/hrm/session-enrollments?limit=200", "/api/hrm/learning-records?limit=200", $"/api/aud/history/hrm.session_enrollments/{seat}" })
        {
            Assert.DoesNotContain(words, (await _h.GetAsync(o.Hr, url, Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Equal(e1, await _h.ScalarAsync<Guid>("select employment_id from hrm.session_enrollments where id = $1", Ct, seat));
    }

    private async Task<Guid> EnrolManagedAsync(Org o, Guid session, Guid user, Guid manager)
    {
        var asked = await AskAsync(user, session);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await ApproveAsync(manager, asked);
        var id = asked.Json.GetProperty("id").GetGuid();
        if (await StatusAsync(id) != "enrolled")
        {
            await ApproveAsync(o.Approver, asked);
        }

        return id;
    }

    private async Task<Guid> UploadAsync(Guid user, Guid employment, string content)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(LearningEvents.OwnerType), "OwnerType" }, { new StringContent(employment.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nA certificate. " + content + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", content + ".pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    private async Task Refused(string sql, params object?[] values)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));
        Assert.Equal("ck_learning_records_append_only", ex.ConstraintName);
    }
}
