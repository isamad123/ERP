#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Contracts.Performance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Performance;

/// <summary>
/// Performance of slice S1.49a through the real API pipeline, the real access engine, the real workflow engine and a real PostgreSQL: FR-HRM-PRF-01 (cycles, eligibility rules,
/// participants with reasons, phases, deadline reminders, a closed cycle takes no change), FR-HRM-PRF-02 (goals with weights and targets, cascade whose weights add up, approval by
/// the line manager, versions after approval, progress computed in decimal with an append-only history and evidence), GHR-09 (data scope: an employee manages their own goals, a
/// manager the team's) and FR-XM-32 (nobody approves their own goal). Company dates come from the Asia/Karachi harness clock.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string P = "/api/hrm/performance";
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

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) PlaceA, (Guid OrgUnit, Guid Branch) PlaceB, Guid Hr, Guid Approver, Guid Form);

    private sealed record Person(Guid Employment, Guid User);

    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var hr = await _h.UserAsync(Ct);
        var every = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var org = new Org(company, await _h.PlaceAsync(company, Ct), await _h.PlaceAsync(company, Ct), hr, approver, Guid.Empty);
        return org with { Form = await FormAsync(org) };
    }

    private async Task<Person> HireAsync(Org o, (Guid OrgUnit, Guid Branch) place, Guid? manager = null, string role = "employee")
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(o.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = o.Company, employeeType = "permanent", joiningDate = Iso(Today.AddYears(-1)),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var employment = answer.Json.GetProperty("id").GetGuid();
        var user = await _h.UserAsync(Ct, null, role);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        return new Person(employment, user);
    }

    private async Task<Guid> FormAsync(Org o, bool publish = true)
    {
        var created = await _h.PostAsync(o.Hr, "/api/hrm/forms", new { companyId = o.Company, code = Code("APP"), nameI18n = new { en = "Annual appraisal", ur = "سالانہ جائزہ" }, purpose = "appraisal" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var id = created.Json.GetProperty("id").GetGuid();
        if (!publish)
        {
            return id;
        }

        var detail = await _h.GetAsync(o.Hr, $"/api/hrm/forms/{id}/detail", Ct);
        var draft = detail.Json.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("status").GetString() == "draft");
        var schema = new
        {
            scales = new[] { new { code = "five", name = new { en = "Five points", ur = "پانچ درجے" }, min = 1, max = 5 } },
            blocks = new object[]
            {
                new { id = "s_self", kind = "section", label = new { en = "Self assessment", ur = "اپنا جائزہ" }, access = new[] { "employee" } },
                new { id = "self_notes", kind = "long_text", label = new { en = "Your notes", ur = "آپ کے نوٹس" }, mandatory = true },
                new { id = "s_mgr", kind = "section", label = new { en = "Manager assessment", ur = "مینیجر کا جائزہ" }, access = new[] { "manager" } },
                new { id = "c_quality", kind = "competency", label = new { en = "Quality of work", ur = "کام کا معیار" }, scale = "five", weight = 3, mandatory = true },
            },
        };
        var saved = await _h.PutAsync(o.Hr, $"/api/hrm/form-versions/{draft.GetProperty("id").GetGuid()}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var published = await _h.PostAsync(o.Hr, $"/api/hrm/form-versions/{draft.GetProperty("id").GetGuid()}/publish", null, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return id;
    }

    private Dictionary<string, string> Phases(int goalSetting = 20) => new Dictionary<string, string>
    {
        ["goal_setting"] = Iso(Today.AddDays(goalSetting)),
        ["self_review"] = Iso(Today.AddDays(300)),
        ["manager_review"] = Iso(Today.AddDays(320)),
        ["calibration_input"] = Iso(Today.AddDays(330)),
        ["sign_off"] = Iso(Today.AddDays(345)),
    };

    private static object UnitRule(Guid unit) => new { conditions = new[] { new { attribute = "unit", @operator = "in", values = new[] { unit } } } };

    private object CycleBody(Org o, object? rule = null, string? name = null, Guid? form = null, int goalSetting = 20) => new
    {
        companyId = o.Company,
        name = name ?? Code("FY"),
        cycleType = "annual",
        periodStart = Iso(Today.AddDays(-10)),
        periodEnd = Iso(Today.AddDays(350)),
        formId = form ?? o.Form,
        eligibilityRule = rule ?? UnitRule(o.PlaceA.OrgUnit),
        phases = Phases(goalSetting),
        reviewTypes = new[] { "self", "manager" },
    };

    private async Task<Guid> CycleAsync(Org o, object? rule = null, int goalSetting = 20, bool open = true)
    {
        var made = await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o, rule, goalSetting: goalSetting), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var generated = await _h.PostAsync(o.Hr, $"{P}/cycles/{id}/participants/generate", new { }, Ct);
        Assert.True(generated.Status == HttpStatusCode.Created, generated.Body);
        if (open)
        {
            var opened = await _h.PostAsync(o.Hr, $"{P}/cycles/{id}/open", new { }, Ct);
            Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        }

        return id;
    }

    private static object Target(decimal value = 100m) => new { value, unit = "sales", direction = "higher" };

    private object GoalBody(Guid cycle, string title = "Raise sales", decimal weight = 0.5m, Guid? owner = null, object? target = null, string framework = "kpi") =>
        new { cycleId = cycle, ownerEmploymentId = owner, framework, title, weight, target = target ?? Target(), dueDate = Iso(Today.AddDays(200)) };

    private async Task<Guid> GoalAsync(Guid user, Guid cycle, string title = "Raise sales", decimal weight = 0.5m, Guid? owner = null, object? target = null)
    {
        var made = await _h.PostAsync(user, P + "/goals", GoalBody(cycle, title, weight, owner, target), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<Guid> TaskOfAsync(Guid goal) =>
        _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1", Ct, goal);

    private async Task<Answer> DecideAsync(Guid approver, Guid goal, string action)
    {
        var done = await _h.PostAsync(approver, $"/api/wf/tasks/{await TaskOfAsync(goal)}/{action}", new { comment = "ok" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        return done;
    }

    /// <summary>The person submits the goal and the approver (their line manager, or HR when they have none) approves it.</summary>
    private async Task<Guid> AgreedGoalAsync(Person employee, Guid approver, Guid cycle, string title = "Raise sales", decimal weight = 0.5m, object? target = null)
    {
        var goal = await GoalAsync(employee.User, cycle, title, weight, null, target);
        var submitted = await _h.PostAsync(employee.User, $"{P}/goals/{goal}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        await DecideAsync(approver, goal, "approve");
        Assert.Equal("agreed", await StatusAsync(goal));
        return goal;
    }

    private Task<string> StatusAsync(Guid goal) => _h.ScalarAsync<string>("select status from hrm.goals where id = $1", Ct, goal);

    private async Task<(Person Manager, Person E1, Person E2, Person E3)> TeamAsync(Org o)
    {
        var manager = await HireAsync(o, o.PlaceA, null, "line_manager");
        var e1 = await HireAsync(o, o.PlaceA, manager.Employment);
        var e2 = await HireAsync(o, o.PlaceA, manager.Employment);
        var e3 = await HireAsync(o, o.PlaceB);
        return (manager, e1, e2, e3);
    }

    // ------------------------------------------------------------------ FR-HRM-PRF-01: cycles, eligibility, participants

    [Fact]
    public async Task FR_HRM_PRF_01_the_eligibility_rule_picks_the_people_of_the_unit_a_preview_writes_nothing_and_a_second_run_adds_nobody_twice()
    {
        var o = await OrgAsync();
        var (manager, e1, e2, e3) = await TeamAsync(o);
        var made = await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var cycle = made.Json.GetProperty("id").GetGuid();
        Assert.Equal("draft", made.Json.GetProperty("status").GetString());

        var preview = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants/generate", new { preview = true }, Ct);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal(3, preview.Json.GetProperty("added").GetInt32()); // the manager and the two employees of unit A
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.review_participants where cycle_id = $1", Ct, cycle));

        var generated = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants/generate", new { }, Ct);
        Assert.Equal(HttpStatusCode.Created, generated.Status);
        Assert.Equal(3, generated.Json.GetProperty("added").GetInt32());
        var rows = await _h.GetAsync(o.Hr, $"{P}/cycles/{cycle}/participants", Ct);
        var ids = rows.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToHashSet();
        Assert.Equal(new HashSet<Guid> { manager.Employment, e1.Employment, e2.Employment }, ids);
        Assert.DoesNotContain(e3.Employment, ids);
        Assert.All(rows.Json.GetProperty("items").EnumerateArray(), i => Assert.Equal("rule", i.GetProperty("source").GetString()));
        var first = rows.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetGuid() == e1.Employment);
        Assert.Equal(manager.Employment, first.GetProperty("managerEmploymentId").GetGuid());

        var again = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants/generate", new { }, Ct);
        Assert.Equal(0, again.Json.GetProperty("added").GetInt32());
        Assert.Equal(3, again.Json.GetProperty("alreadyIn").GetInt32());
        Assert.Equal(3, await _h.ScalarAsync<long>("select count(*) from hrm.review_participants where cycle_id = $1", Ct, cycle));
    }

    [Fact]
    public async Task FR_HRM_PRF_01_participants_can_be_added_and_left_out_with_a_reason_and_a_left_out_person_is_not_added_again_by_the_rule()
    {
        var o = await OrgAsync();
        var (_, e1, _, e3) = await TeamAsync(o);
        var cycle = await CycleAsync(o, open: false);

        var noReason = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants", new { employmentId = e3.Employment }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        var added = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants", new { employmentId = e3.Employment, reason = "Moves to unit A next month" }, Ct);
        Assert.Equal(HttpStatusCode.Created, added.Status);
        Assert.Equal("manual", added.Json.GetProperty("source").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants", new { employmentId = e3.Employment, reason = "again" }, Ct)).Status);

        var participant = await _h.ScalarAsync<Guid>("select id from hrm.review_participants where cycle_id = $1 and employment_id = $2", Ct, cycle, e1.Employment);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{P}/participants/{participant}/exclude", new { }, Ct)).Status);
        var left = await _h.PostAsync(o.Hr, $"{P}/participants/{participant}/exclude", new { reason = "On long leave all year" }, Ct);
        Assert.Equal(HttpStatusCode.OK, left.Status);
        Assert.Equal("excluded", left.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/participants/{participant}/exclude", new { reason = "twice" }, Ct)).Status);
        var regenerated = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants/generate", new { }, Ct);
        Assert.Equal(0, regenerated.Json.GetProperty("added").GetInt32());
        Assert.Equal(1, regenerated.Json.GetProperty("leftOut").GetInt32());
        Assert.Equal("excluded", await _h.ScalarAsync<string>("select status from hrm.review_participants where id = $1", Ct, participant));

        var back = await _h.PostAsync(o.Hr, $"{P}/participants/{participant}/include", new { reason = "Returned early" }, Ct);
        Assert.Equal("not_started", back.Json.GetProperty("status").GetString());
        // Only HR manages participants and cycles: an employee is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(e1.User, $"{P}/cycles/{cycle}/participants", new { employmentId = e3.Employment, reason = "me" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(e1.User, P + "/cycles", CycleBody(o), Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PRF_01_a_cycle_needs_valid_phases_a_published_form_and_participants_and_moves_through_its_phases_to_closed()
    {
        var o = await OrgAsync();
        await TeamAsync(o);
        var bad = await _h.PostAsync(o.Hr, P + "/cycles", new
        {
            companyId = o.Company, name = "Bad", cycleType = "annual", periodStart = Iso(Today), periodEnd = Iso(Today.AddDays(300)), formId = o.Form, eligibilityRule = UnitRule(o.PlaceA.OrgUnit),
            phases = new { goal_setting = Iso(Today.AddDays(30)), self_review = Iso(Today.AddDays(20)), manager_review = Iso(Today.AddDays(40)), calibration_input = Iso(Today.AddDays(50)), sign_off = Iso(Today.AddDays(60)) },
            reviewTypes = new[] { "self" },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.hrm.performance.phases_out_of_order", bad.Body, StringComparison.Ordinal);
        var unknownUnit = await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o, UnitRule(Guid.NewGuid())), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownUnit.Status);
        var wrongRule = await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o, new { conditions = new[] { new { attribute = "salary", @operator = "in", values = new[] { 1 } } } }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongRule.Status);
        var wrongForm = await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o, form: Guid.NewGuid()), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongForm.Status);

        // No participants: cannot open. A form without a published version: cannot open.
        var empty = (await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o), Ct)).Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{empty}/open", new { }, Ct)).Status);
        var draftForm = await FormAsync(o, publish: false);
        var withDraftForm = (await _h.PostAsync(o.Hr, P + "/cycles", CycleBody(o, form: draftForm), Ct)).Json.GetProperty("id").GetGuid();
        await _h.PostAsync(o.Hr, $"{P}/cycles/{withDraftForm}/participants/generate", new { }, Ct);
        var notPublished = await _h.PostAsync(o.Hr, $"{P}/cycles/{withDraftForm}/open", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, notPublished.Status);
        Assert.Contains("form_not_published", notPublished.Body, StringComparison.Ordinal);

        var cycle = await CycleAsync(o);
        Assert.Equal("goal_setting", await _h.ScalarAsync<string>("select status from hrm.review_cycles where id = $1", Ct, cycle));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/open", new { }, Ct)).Status);
        // An open cycle takes a new name and new deadlines, not a new form or period.
        var renamed = await _h.PutAsync(o.Hr, $"{P}/cycles/{cycle}", new { name = "Renamed" }, Ct);
        Assert.Equal(HttpStatusCode.OK, renamed.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(o.Hr, $"{P}/cycles/{cycle}", new { cycleType = "quarterly" }, Ct)).Status);
        Assert.Equal("in_progress", (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/advance", new { }, Ct)).Json.GetProperty("status").GetString());
        Assert.Equal("reviewing", (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/advance", new { }, Ct)).Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/advance", new { }, Ct)).Status);
        var closed = await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/close", new { }, Ct);
        Assert.Equal("closed", closed.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/close", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(o.Hr, $"{P}/cycles/{cycle}", new { name = "After close" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PRF_01_closing_a_cycle_stops_edits_in_the_api_and_in_the_database()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle);
        var draft = await GoalAsync(e1.User, cycle, "Draft goal", 0.25m);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/close", new { }, Ct)).Status);

        // The API: no goal, no change, no progress, no participant.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, "Late"), Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(e1.User, $"{P}/goals/{draft}", new { title = "Changed" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 10 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/participants/generate", new { }, Ct)).Status);

        // The database refuses what the API never sends.
        var goalRefused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.goals set title = 'x' where id = $1", Ct, goal));
        Assert.Equal("ck_review_cycle_closed", goalRefused.ConstraintName);
        var participantRefused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.review_participants set status = 'excluded' where cycle_id = $1", Ct, cycle));
        Assert.Equal("ck_review_cycle_closed", participantRefused.ConstraintName);
        var updateRefused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(
            "insert into hrm.goal_updates (id, company_id, goal_id, progress_pct, created_at, created_by) values ($1, $2, $3, 0.5, now(), $4)", Ct, Guid.CreateVersion7(), o.Company, goal, o.Hr));
        Assert.Equal("ck_review_cycle_closed", updateRefused.ConstraintName);
        var cycleRefused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.review_cycles set name = 'x' where id = $1", Ct, cycle));
        Assert.Equal("ck_review_cycle_closed", cycleRefused.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_PRF_01_a_phase_deadline_that_has_passed_reminds_each_person_once_and_a_person_with_an_approved_goal_is_not_reminded_to_set_goals()
    {
        var o = await OrgAsync();
        var (manager, e1, e2, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o, goalSetting: 5);
        await AgreedGoalAsync(e1, manager.User, cycle); // e1 has set goals: goal setting does not concern them any more

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync(PerformanceEvents.PhaseJob, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0, await CountEventsAsync(cycle)); // the deadline is five days away

        _h.Clock.Advance(TimeSpan.FromDays(6));
        await rig.QueueAsync(PerformanceEvents.PhaseJob, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(2, await CountEventsAsync(cycle)); // the manager and e2 (the manager has no goal yet, e1 has)
        var recipients = (await _h.ScalarAsync<string[]>("select array_agg(payload->>'recipient_user_id' order by payload->>'recipient_user_id') from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, PerformanceEvents.PhaseDue, cycle)).ToHashSet();
        Assert.Equal(new HashSet<string> { manager.User.ToString(), e2.User.ToString() }, recipients);
        Assert.DoesNotContain(e1.User.ToString(), recipients);
        Assert.Equal("goal_setting", await _h.ScalarAsync<string>("select payload->>'phase' from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 limit 1", Ct, PerformanceEvents.PhaseDue, cycle));

        // Once: a second run the same day adds nothing; the phase is recorded on the cycle.
        await rig.QueueAsync(PerformanceEvents.PhaseJob, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(2, await CountEventsAsync(cycle));
        Assert.True(await _h.ScalarAsync<bool>("select phase_reminders ? 'goal_setting' from hrm.review_cycles where id = $1", Ct, cycle));

        // A closed cycle is never reminded.
        await _h.PostAsync(o.Hr, $"{P}/cycles/{cycle}/close", new { }, Ct);
        _h.Clock.Advance(TimeSpan.FromDays(400));
        await rig.QueueAsync(PerformanceEvents.PhaseJob, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(2, await CountEventsAsync(cycle));
    }

    private Task<long> CountEventsAsync(Guid cycle) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, PerformanceEvents.PhaseDue, cycle);

    // ------------------------------------------------------------------ FR-HRM-PRF-02: goals and approval

    [Fact]
    public async Task FR_HRM_PRF_02_an_employee_sets_a_goal_the_line_manager_approves_it_and_the_person_is_marked_goals_set()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);

        var goal = await GoalAsync(e1.User, cycle);
        Assert.Equal(e1.Employment, await _h.ScalarAsync<Guid>("select owner_employment_id from hrm.goals where id = $1", Ct, goal));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 10 }, Ct)).Status); // not approved yet
        var submitted = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        Assert.True(submitted.Json.GetProperty("goal").GetProperty("waiting").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(e1.User, $"{P}/goals/{goal}", new { title = "Edit while waiting" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/submit", new { }, Ct)).Status);

        // FR-XM-32: the owner cannot decide their own goal; the line manager can.
        var own = await _h.PostAsync(e1.User, $"/api/wf/tasks/{await TaskOfAsync(goal)}/approve", new { comment = "me" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, own.Status);
        Assert.Equal("draft", await StatusAsync(goal));
        await DecideAsync(manager.User, goal, "approve");
        Assert.Equal("agreed", await StatusAsync(goal));
        Assert.True(await _h.ScalarAsync<bool>("select approved_at is not null from hrm.goals where id = $1", Ct, goal));
        Assert.Equal("goals_set", await _h.ScalarAsync<string>("select status from hrm.review_participants where cycle_id = $1 and employment_id = $2", Ct, cycle, e1.Employment));
        Assert.Equal(manager.Employment, await _h.ScalarAsync<Guid>("select line_manager_employment_id from hrm.goals where id = $1", Ct, goal));
    }

    [Fact]
    public async Task FR_HRM_PRF_02_a_rejected_goal_goes_back_to_draft_and_can_be_changed_and_asked_again()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await GoalAsync(e1.User, cycle);
        await _h.PostAsync(e1.User, $"{P}/goals/{goal}/submit", new { }, Ct);
        await DecideAsync(manager.User, goal, "reject");
        Assert.Equal("draft", await StatusAsync(goal));
        Assert.True(await _h.ScalarAsync<bool>("select workflow_instance_id is null from hrm.goals where id = $1", Ct, goal));
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(e1.User, $"{P}/goals/{goal}", new { title = "Sharper goal" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/submit", new { }, Ct)).Status);
        await DecideAsync(manager.User, goal, "approve");
        Assert.Equal("agreed", await StatusAsync(goal));
        Assert.Equal("goal_setting", await _h.ScalarAsync<string>("select c.status from hrm.review_cycles c join hrm.goals g on g.cycle_id = c.id where g.id = $1", Ct, goal));
    }

    [Fact]
    public async Task GHR_09_a_person_manages_only_their_own_goals_a_manager_the_teams_and_HR_everyones_and_a_goal_needs_a_participant()
    {
        var o = await OrgAsync();
        var (manager, e1, e2, e3) = await TeamAsync(o);
        var cycle = await CycleAsync(o);

        // e1 cannot make a goal for e2; the manager can (own team); e3 (unit B, not in the cycle) cannot have one; HR can for anyone who takes part.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, owner: e2.Employment), Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(manager.User, P + "/goals", GoalBody(cycle, owner: e2.Employment), Ct)).Status);
        var notInCycle = await _h.PostAsync(o.Hr, P + "/goals", GoalBody(cycle, owner: e3.Employment), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, notInCycle.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(manager.User, P + "/goals", GoalBody(cycle, owner: e3.Employment), Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, P + "/goals", GoalBody(cycle, owner: e1.Employment), Ct)).Status);

        // Reads follow the data scope.
        var e1Goals = (await _h.GetAsync(e1.User, $"{P}/goals?cycleId={cycle}", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(e1Goals);
        Assert.Equal(e1.Employment, e1Goals[0].GetProperty("ownerEmploymentId").GetGuid());
        var teamGoals = (await _h.GetAsync(manager.User, $"{P}/goals?cycleId={cycle}&view=team", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, teamGoals.Count);
        Assert.Equal(2, (await _h.GetAsync(o.Hr, $"{P}/goals?cycleId={cycle}", Ct)).Json.GetProperty("items").GetArrayLength());
        var e2Goal = (await _h.GetAsync(manager.User, $"{P}/goals?cycleId={cycle}&employmentId={e2.Employment}", Ct)).Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(e1.User, $"{P}/goals/{e2Goal}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(e1.User, $"{P}/goals/{e2Goal}", new { title = "mine now" }, Ct)).Status);

        // Company and unit goals are HR's; a draft cycle takes no goals; only HR sees the cycles.
        var company = await _h.PostAsync(e1.User, P + "/goals", new { cycleId = cycle, companyGoal = true, framework = "okr", title = "Company", weight = 1m, target = Target() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, company.Status);
        var okCompany = await _h.PostAsync(o.Hr, P + "/goals", new { cycleId = cycle, companyGoal = true, framework = "okr", title = "Grow the company", weight = 1m, target = Target(1000m) }, Ct);
        Assert.Equal(HttpStatusCode.Created, okCompany.Status);
        Assert.Equal("company", okCompany.Json.GetProperty("level").GetString());
        var unitGoal = await _h.PostAsync(o.Hr, P + "/goals", new { cycleId = cycle, orgUnitId = o.PlaceA.OrgUnit, framework = "scorecard", perspective = "Customer", title = "Unit goal", weight = 0.4m, target = Target() }, Ct);
        Assert.Equal(HttpStatusCode.Created, unitGoal.Status);
        Assert.Equal("unit", unitGoal.Json.GetProperty("level").GetString());
        var draftCycle = await CycleAsync(o, open: false);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, P + "/goals", GoalBody(draftCycle, owner: e1.Employment), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(e1.User, P + "/cycles", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(o.Hr, P + "/cycles", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PRF_02_goal_checks_refuse_a_bad_weight_framework_or_target()
    {
        var o = await OrgAsync();
        var (_, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, weight: 1.5m), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, weight: 0m), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, framework: "bsc"), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, title: " "), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, target: new { value = 5, direction = "lower" }), Ct)).Status); // lower needs a starting figure
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, target: new { value = 5, start = 25, direction = "lower", unit = "days" }), Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(e1.User, P + "/goals", GoalBody(cycle, title: "Ship the milestone", weight: 0.1m, target: new { direction = "none", unit = "milestone" }), Ct)).Status);
    }

    // ------------------------------------------------------------------ FR-HRM-PRF-02: cascade

    private async Task<Guid> CompanyGoalAsync(Org o, Guid cycle, decimal weight = 1m, decimal value = 1000m)
    {
        var made = await _h.PostAsync(o.Hr, P + "/goals", new { cycleId = cycle, companyGoal = true, framework = "okr", title = "Grow the company", weight, target = Target(value) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(o.Hr, $"{P}/goals/{id}/submit", new { }, Ct)).Status);
        await DecideAsync(o.Approver, id, "approve"); // a company goal has no owner: HR decides
        return id;
    }

    private static object Child(Guid? owner, decimal weight, string title = "Sub goal", Guid? unit = null) => new { ownerEmploymentId = owner, orgUnitId = unit, title, weight, target = Target(50m), dueDate = "2030-01-01" };

    [Fact]
    public async Task FR_HRM_PRF_02_the_weights_of_sub_goals_must_add_up_to_the_weight_of_the_parent_or_the_save_is_refused()
    {
        var o = await OrgAsync();
        var (_, e1, e2, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var parent = await CompanyGoalAsync(o, cycle, 0.8m);

        var short1 = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 0.3m), Child(e2.Employment, 0.3m) } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, short1.Status);
        Assert.Contains("weights_mismatch", short1.Body, StringComparison.Ordinal);
        var over = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 0.5m), Child(e2.Employment, 0.5m) } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, over.Status);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.goals where parent_goal_id = $1", Ct, parent));

        var ok = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 0.3m), Child(e2.Employment, 0.5m) } }, Ct);
        Assert.Equal(HttpStatusCode.Created, ok.Status);
        Assert.Equal(2, ok.Json.GetProperty("children").GetArrayLength());
        Assert.Equal(0.8m, await _h.ScalarAsync<decimal>("select sum(weight) from hrm.goals where parent_goal_id = $1 and status = 'draft'", Ct, parent));
        Assert.All(ok.Json.GetProperty("children").EnumerateArray(), c => Assert.Equal("okr", c.GetProperty("framework").GetString()));

        // A child's weight cannot change alone (the sum is checked at commit, by the database too).
        var child = ok.Json.GetProperty("children")[0].GetProperty("id").GetGuid();
        var alone = await _h.PutAsync(o.Hr, $"{P}/goals/{child}", new { weight = 0.2m }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, alone.Status);
        Assert.Contains("weight_locked", alone.Body, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.goals set weight = 0.2 where id = $1", Ct, child));
        Assert.Equal("ck_goals_weight_sum", refused.ConstraintName);
        Assert.Equal(0.3m, await _h.ScalarAsync<decimal>("select weight from hrm.goals where id = $1", Ct, child));

        // A cascade replaces the set: the earlier sub-goals are cancelled, the new ones weigh the parent's weight again.
        var replaced = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 0.8m, "Alone") } }, Ct);
        Assert.Equal(HttpStatusCode.Created, replaced.Status);
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.goals where parent_goal_id = $1 and status = 'cancelled'", Ct, parent));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.goals where parent_goal_id = $1 and status = 'draft'", Ct, parent));
        var tree = await _h.GetAsync(o.Hr, $"{P}/cycles/{cycle}/goal-tree?rootGoalId={parent}", Ct);
        Assert.Equal(2, tree.Json.GetProperty("items").GetArrayLength()); // the parent and its one live sub-goal
        Assert.Equal(0.8m, tree.Json.GetProperty("items")[0].GetProperty("weight").GetDecimal());
    }

    [Fact]
    public async Task FR_HRM_PRF_02_a_cascade_names_people_of_the_cycle_or_units_only_and_a_goal_cannot_sit_below_itself()
    {
        var o = await OrgAsync();
        var (_, e1, _, e3) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var parent = await CompanyGoalAsync(o, cycle, 1m);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e3.Employment, 1m) } }, Ct)).Status); // not in the cycle
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(null, 1m) } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = Array.Empty<object>() }, Ct)).Status);
        var unit = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(null, 0.4m, "Unit A", o.PlaceA.OrgUnit), Child(e1.Employment, 0.6m) } }, Ct);
        Assert.Equal(HttpStatusCode.Created, unit.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(e1.User, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 1m) } }, Ct)).Status); // not in e1's scope

        // The database refuses a parent that is the goal itself or something below it, and a parent of another company.
        var child = unit.Json.GetProperty("children")[1].GetProperty("id").GetGuid();
        var self = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.goals set parent_goal_id = id where id = $1", Ct, child));
        Assert.Equal("ck_goals_parent_cycle", self.ConstraintName);
        var below = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.goals set parent_goal_id = $2 where id = $1", Ct, parent, child));
        Assert.Equal("ck_goals_parent_cycle", below.ConstraintName);
    }

    // ------------------------------------------------------------------ FR-HRM-PRF-02: versions

    [Fact]
    public async Task FR_HRM_PRF_02_an_edit_after_approval_is_a_new_version_that_needs_approval_and_the_old_one_stays_in_force_until_then()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle, "Raise sales", 0.5m, Target(100m));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(e1.User, $"{P}/goals/{goal}", new { title = "Direct edit" }, Ct)).Status); // an approved goal is not edited in place
        var progress = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 40 }, Ct);
        Assert.Equal(HttpStatusCode.Created, progress.Status);

        var version = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/versions", new { title = "Raise sales (new target)", target = Target(200m) }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, version.Status);
        var next = version.Json.GetProperty("goal").GetProperty("id").GetGuid();
        Assert.Equal(2, version.Json.GetProperty("goal").GetProperty("versionNo").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/versions", new { title = "again" }, Ct)).Status);
        Assert.Equal("in_progress", await StatusAsync(goal)); // still in force, with its progress
        Assert.True(await _h.ScalarAsync<bool>("select superseded_at is null from hrm.goals where id = $1", Ct, goal));
        var listed = (await _h.GetAsync(e1.User, $"{P}/goals?cycleId={cycle}", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(listed); // the waiting version is not a second goal
        Assert.Equal(next, listed[0].GetProperty("pendingVersionId").GetGuid());

        await DecideAsync(manager.User, next, "approve");
        Assert.True(await _h.ScalarAsync<bool>("select superseded_at is not null from hrm.goals where id = $1", Ct, goal));
        Assert.Equal("in_progress", await StatusAsync(next)); // takes over the progress
        Assert.Equal(0.4m, await _h.ScalarAsync<decimal>("select progress_pct from hrm.goals where id = $1", Ct, next));
        var now = (await _h.GetAsync(e1.User, $"{P}/goals?cycleId={cycle}", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(now);
        Assert.Equal(next, now[0].GetProperty("id").GetGuid());
        var detail = await _h.GetAsync(e1.User, $"{P}/goals/{next}", Ct);
        Assert.Equal(2, detail.Json.GetProperty("versions").GetArrayLength());
        // The history runs through the earlier version.
        Assert.Equal(1, (await _h.GetAsync(e1.User, $"{P}/goals/{next}/progress", Ct)).Json.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task FR_HRM_PRF_02_a_rejected_new_version_is_cancelled_and_the_approved_goal_stays_and_the_weight_of_a_cascaded_goal_cannot_change_alone()
    {
        var o = await OrgAsync();
        var (manager, e1, e2, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle);
        var version = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/versions", new { title = "Different" }, Ct);
        var next = version.Json.GetProperty("goal").GetProperty("id").GetGuid();
        await DecideAsync(manager.User, next, "reject");
        Assert.Equal("cancelled", await StatusAsync(next));
        Assert.Equal("agreed", await StatusAsync(goal));
        Assert.True(await _h.ScalarAsync<bool>("select superseded_at is null from hrm.goals where id = $1", Ct, goal));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/versions", new { title = "Third try" }, Ct)).Status); // nothing pending any more

        // A parent with sub-goals keeps its weight when a new version is made; sub-goals follow the new version.
        var parent = await CompanyGoalAsync(o, cycle, 0.6m);
        var cascade = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e2.Employment, 0.6m) } }, Ct);
        Assert.Equal(HttpStatusCode.Created, cascade.Status);
        var weightChange = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/versions", new { weight = 0.7m }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, weightChange.Status);
        var renamed = await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/versions", new { title = "Grow the company faster" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, renamed.Status);
        var parentNext = renamed.Json.GetProperty("goal").GetProperty("id").GetGuid();
        await DecideAsync(o.Approver, parentNext, "approve");
        Assert.Equal(parentNext, await _h.ScalarAsync<Guid>("select parent_goal_id from hrm.goals where id = $1", Ct, cascade.Json.GetProperty("children")[0].GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task FR_HRM_PRF_02_a_goal_can_be_cancelled_with_what_hangs_below_it_but_not_while_it_waits()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var parent = await CompanyGoalAsync(o, cycle, 1m);
        await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cascade", new { children = new[] { Child(e1.Employment, 1m) } }, Ct);
        var waiting = await GoalAsync(e1.User, cycle, "Waiting", 0.2m);
        await _h.PostAsync(e1.User, $"{P}/goals/{waiting}/submit", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(e1.User, $"{P}/goals/{waiting}/cancel", new { }, Ct)).Status);
        await DecideAsync(manager.User, waiting, "reject");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(e1.User, $"{P}/goals/{waiting}/cancel", new { }, Ct)).Status);
        Assert.Equal("cancelled", await StatusAsync(waiting));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"{P}/goals/{parent}/cancel", new { }, Ct)).Status);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.goals where parent_goal_id = $1 and status <> 'cancelled'", Ct, parent));
    }

    // ------------------------------------------------------------------ FR-HRM-PRF-02: progress

    [Fact]
    public async Task FR_HRM_PRF_02_progress_is_computed_in_decimal_from_the_target_and_kept_as_an_append_only_history()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle, "Close deals", 0.5m, Target(3m));

        var one = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 1, comment = "First deal" }, Ct);
        Assert.Equal(HttpStatusCode.Created, one.Status);
        Assert.Equal(0.333333m, one.Json.GetProperty("update").GetProperty("progress").GetDecimal()); // one third, exact to six decimals, never a float
        Assert.Equal("in_progress", one.Json.GetProperty("goal").GetProperty("status").GetString());
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // the harness clock stands still: the history is in the order of time
        var two = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = "2", comment = "Second" }, Ct);
        Assert.Equal(0.666667m, two.Json.GetProperty("update").GetProperty("progress").GetDecimal());
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        var over = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 5 }, Ct);
        Assert.Equal(1m, over.Json.GetProperty("update").GetProperty("progress").GetDecimal());
        Assert.Equal(1m, await _h.ScalarAsync<decimal>("select progress_pct from hrm.goals where id = $1", Ct, goal));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = "many" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { comment = "nothing" }, Ct)).Status);

        var answer = await _h.GetAsync(manager.User, $"{P}/goals/{goal}/progress", Ct);
        Erp.IntegrationTests.Web.WebAnswers.Same("goal-progress", answer.Json); // G33 (B160): the figure is an object {value}, and the page is tested with this very answer
        var history = answer.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, history.Count);
        Assert.Equal("Second", history[1].GetProperty("comment").GetString()); // newest first

        // The history is append-only in the database: no change, no delete, for any login.
        var id = await _h.ScalarAsync<Guid>("select id from hrm.goal_updates where goal_id = $1 order by created_at, id limit 1", Ct, goal);
        var changed = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.goal_updates set progress_pct = 0.9 where id = $1", Ct, id));
        Assert.Contains("append-only", changed.MessageText, StringComparison.OrdinalIgnoreCase);
        var deleted = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.goal_updates where id = $1", Ct, id));
        Assert.Contains("append-only", deleted.MessageText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, await _h.ScalarAsync<long>("select count(*) from hrm.goal_updates where goal_id = $1", Ct, goal));

        // Lower is better, from a starting figure.
        var lower = await AgreedGoalAsync(e1, manager.User, cycle, "Cut returns", 0.2m, new { value = 5, start = 25, direction = "lower", unit = "percent" });
        Assert.Equal(0.5m, (await _h.PostAsync(e1.User, $"{P}/goals/{lower}/progress", new { actual = 15 }, Ct)).Json.GetProperty("update").GetProperty("progress").GetDecimal());
        // A goal without a number takes the percentage entered.
        var milestone = await AgreedGoalAsync(e1, manager.User, cycle, "Ship it", 0.1m, new { direction = "none", unit = "milestone" });
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, $"{P}/goals/{milestone}/progress", new { comment = "half way" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(e1.User, $"{P}/goals/{milestone}/progress", new { progress = 1.5 }, Ct)).Status);
        Assert.Equal(0.5m, (await _h.PostAsync(e1.User, $"{P}/goals/{milestone}/progress", new { progress = 0.5 }, Ct)).Json.GetProperty("update").GetProperty("progress").GetDecimal());
    }

    [Fact]
    public async Task FR_HRM_PRF_02_progress_is_recorded_by_the_owner_the_manager_or_HR_inside_their_scope_with_evidence_files_of_the_goal_only()
    {
        var o = await OrgAsync();
        var (manager, e1, e2, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle);
        var other = await AgreedGoalAsync(e2, manager.User, cycle);

        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(e2.User, $"{P}/goals/{goal}/progress", new { actual = 5 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(manager.User, $"{P}/goals/{goal}/progress", new { actual = 5 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, $"{P}/goals/{goal}/progress", new { actual = 6 }, Ct)).Status);

        var evidence = await UploadAsync(e1.User, goal, "evidence-1");
        var unknown = await UploadAsync(e2.User, other, "evidence-2");
        var withFile = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 30, comment = "Signed contract", fileIds = new[] { evidence } }, Ct);
        Assert.Equal(HttpStatusCode.Created, withFile.Status);
        Assert.Equal(evidence, withFile.Json.GetProperty("update").GetProperty("fileIds")[0].GetGuid());
        var foreign = await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 31, fileIds = new[] { unknown } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        Assert.Contains("file_unknown", foreign.Body, StringComparison.Ordinal);
        // Evidence is readable by the owner and the manager, not by another employee.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(manager.User, $"/api/doc/attachments/{evidence}/content", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(e2.User, $"/api/doc/attachments/{evidence}/content", Ct)).Status);
    }

    private async Task<Guid> UploadAsync(Guid user, Guid goal, string content)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(PerformanceEvents.OwnerType), "OwnerType" }, { new StringContent(goal.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nEvidence. " + content + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", content + ".pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FR_HRM_PRF_01_the_my_view_shows_the_cycles_a_person_takes_part_in_and_never_a_draft_one()
    {
        var o = await OrgAsync();
        var (manager, e1, _, e3) = await TeamAsync(o);
        var draft = await CycleAsync(o, open: false);
        var cycle = await CycleAsync(o);
        await AgreedGoalAsync(e1, manager.User, cycle);
        var mine = await _h.GetAsync(e1.User, P + "/my", Ct);
        Assert.Equal(HttpStatusCode.OK, mine.Status);
        var cycles = mine.Json.GetProperty("cycles").EnumerateArray().ToList();
        Assert.Single(cycles);
        Assert.Equal(cycle, cycles[0].GetProperty("cycleId").GetGuid());
        Assert.DoesNotContain(draft.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.Equal("goals_set", cycles[0].GetProperty("participantStatus").GetString());
        Assert.Equal(1, cycles[0].GetProperty("goalsByStatus").GetProperty("agreed").GetInt32());
        Assert.Equal(2, (await _h.GetAsync(manager.User, P + "/my", Ct)).Json.GetProperty("cycles")[0].GetProperty("teamSize").GetInt32());
        Assert.Empty((await _h.GetAsync(e3.User, P + "/my", Ct)).Json.GetProperty("cycles").EnumerateArray());
    }

    /// <summary>B159 (G34, CR-262): with the shipped roles HR who takes no part makes a goal of the company, another HR person approves it, and it goes down to a unit and on to a person.</summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_02_the_shipped_HR_role_that_takes_no_part_hands_a_goal_of_the_company_down_to_a_unit_and_a_person()
    {
        var o = await OrgAsync();
        var (manager, e1, _, e3) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        async Task<JsonElement> RoundAsync(Guid user)
        {
            var my = await _h.GetAsync(user, P + "/my", Ct);
            Assert.True(my.Status == HttpStatusCode.OK, my.Body);
            return my.Json.GetProperty("cycles").EnumerateArray().Single(c => c.GetProperty("cycleId").GetGuid() == cycle);
        }

        static List<string?> Levels(JsonElement round) => [.. round.GetProperty("goalLevels").EnumerateArray().Select(l => l.GetString())];
        var round = await RoundAsync(hr);
        Assert.Equal(JsonValueKind.Null, round.GetProperty("participantId").ValueKind);
        Assert.Equal(["company", "unit"], Levels(round));
        Assert.Empty(Levels(await RoundAsync(manager.User))); // the direct team: persons only
        Assert.Empty(Levels(await RoundAsync(e1.User)));
        Assert.DoesNotContain(cycle.ToString(), (await _h.GetAsync(e3.User, P + "/my", Ct)).Body, StringComparison.Ordinal);

        // Reading the names of rounds is not running them: a manager with that right still finds only the rounds of the own people.
        var elsewhere = await CycleAsync(o, UnitRule(o.PlaceB.OrgUnit));
        await _h.AssignAsync(manager.User, await _h.RoleAsync(Ct, ["hrm.review_cycles.read"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        Assert.DoesNotContain(elsewhere.ToString(), (await _h.GetAsync(manager.User, P + "/my", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(elsewhere.ToString(), (await _h.GetAsync(hr, P + "/my", Ct)).Body, StringComparison.Ordinal);

        // What the server does not offer it refuses as well.
        Assert.NotEqual(HttpStatusCode.Created, (await _h.PostAsync(manager.User, P + "/goals", new { cycleId = cycle, companyGoal = true, framework = "okr", title = "Mine", weight = 1m, target = Target() }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.Created, (await _h.PostAsync(manager.User, P + "/goals", new { cycleId = cycle, orgUnitId = o.PlaceA.OrgUnit, framework = "okr", title = "Unit", weight = 1m, target = Target() }, Ct)).Status);

        var made = await _h.PostAsync(hr, P + "/goals", new { cycleId = cycle, companyGoal = true, framework = "okr", title = "Grow the company", weight = 1m, target = Target(1000m) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var goal = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(hr, $"{P}/goals/{goal}/submit", new { }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(hr, $"/api/wf/tasks/{await TaskOfAsync(goal)}/approve", new { comment = "mine" }, Ct)).Status); // FR-XM-32
        await DecideAsync(o.Approver, goal, "approve");

        var down = await _h.PostAsync(hr, $"{P}/goals/{goal}/cascade", new { children = new[] { Child(null, 0.6m, "Unit A", o.PlaceA.OrgUnit), Child(e1.Employment, 0.4m, "For one person") } }, Ct);
        Assert.True(down.Status == HttpStatusCode.Created, down.Body);
        var unit = down.Json.GetProperty("children").EnumerateArray().Single(c => c.GetProperty("orgUnitId").ValueKind == JsonValueKind.String).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(hr, $"{P}/goals/{unit}/submit", new { }, Ct)).Status);
        await DecideAsync(o.Approver, unit, "approve");
        var further = await _h.PostAsync(hr, $"{P}/goals/{unit}/cascade", new { children = new[] { Child(e1.Employment, 0.6m, "Part of it") } }, Ct);
        Assert.True(further.Status == HttpStatusCode.Created, further.Body);

        // A goal made for a unit at once, without one above it.
        var single = await _h.PostAsync(hr, P + "/goals", new { cycleId = cycle, orgUnitId = o.PlaceB.OrgUnit, framework = "kpi", title = "Unit B alone", weight = 0.5m, target = Target() }, Ct);
        Assert.True(single.Status == HttpStatusCode.Created, single.Body);

        var tree = await _h.GetAsync(hr, $"{P}/cycles/{cycle}/goal-tree", Ct);
        Assert.True(tree.Status == HttpStatusCode.OK, tree.Body);
        var rows = tree.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(5, rows.Count);
        Assert.All(rows.Where(r => r.GetProperty("orgUnitId").ValueKind == JsonValueKind.String), r => Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("orgUnitName").GetProperty("en").GetString())));
        Assert.Equal(2, rows.Count(r => r.GetProperty("orgUnitName").ValueKind == JsonValueKind.Object));
        Erp.IntegrationTests.Web.WebAnswers.Same("goal-tree", JsonSerializer.SerializeToElement(new { items = rows.OrderBy(r => r.GetProperty("title").GetString(), StringComparer.Ordinal) }), "status", "framework", "title"); // goals made at one moment of the still clock have no order of their own
        Erp.IntegrationTests.Web.WebAnswers.Same("performance-my-hr", (await _h.GetAsync(hr, P + "/my", Ct)).Json.GetProperty("cycles").EnumerateArray().Single(c => c.GetProperty("cycleId").GetGuid() == cycle), "status", "goalLevels");
    }

    /// <summary>B161 (G34, R-3870): a percentage for a goal with a target figure changes nothing and is answered with a key an older phone says in words; the figure recorded before stays.</summary>
    [Fact]
    public async Task G34_FR_HRM_PRF_02_FR_HRM_PRF_11_FR_HRM_MOB_130_a_bare_percentage_for_a_goal_with_a_figure_is_refused_and_the_last_figure_stays()
    {
        var o = await OrgAsync();
        var (manager, e1, _, _) = await TeamAsync(o);
        var cycle = await CycleAsync(o);
        var goal = await AgreedGoalAsync(e1, manager.User, cycle);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(e1.User, $"{P}/goals/{goal}/progress", new { actual = 40 }, Ct)).Status);

        foreach (var user in new[] { e1.User, manager.User, o.Hr })
        {
            var refused = await _h.PostAsync(user, $"{P}/goals/{goal}/progress", new { progress = 0.6, comment = "about sixty" }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            var key = refused.Json.GetProperty("errors").GetProperty("actual")[0].GetString();
            Assert.Equal("errors.hrm.performance.figure.required", key);
            Assert.EndsWith("required", key, StringComparison.Ordinal); // what a phone of before looks for
        }

        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.goal_updates where goal_id = $1", Ct, goal));
        Assert.Equal(0.4m, await _h.ScalarAsync<decimal>("select progress_pct from hrm.goals where id = $1", Ct, goal));
        var item = (await _h.GetAsync(e1.User, $"{P}/goals/{goal}/progress", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(40m, item.GetProperty("actual").GetProperty("value").GetDecimal());
    }
}
