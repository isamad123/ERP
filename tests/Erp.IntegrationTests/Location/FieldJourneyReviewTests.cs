#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// The findings of the fresh review of slice S1.81a (docs/reviews/S1.81-review.md, R-1993 to R-1998): a recorded day never changes with a person's details; whoever any running or planned version
/// covers neither changes, ends, approves nor rejects; the approver reads the rule; the person is told; and the protections no test had noticed.
/// </summary>
public sealed partial class FieldJourneyTests
{
    private static object RuleOf(string attribute, params string[] values) => new { conditions = new[] { new { attribute, @operator = values.Length == 1 ? "equals" : "in", values } } };

    private static object ByRule(LocationRig r, DateOnly from, object rule, long? rowVersion = null) =>
        new { companyId = r.Org.Company, targetKind = "rule", rule, validFrom = Iso(from), note = "Contract readers", rowVersion };

    /// <summary>The worker's record of the day, and the notices it raised handed to their readers.</summary>
    private async Task<string> RecordDayAsync(bool dispatch = false)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync("hrm.field_journey_days", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        var logs = string.Join(" | ", await jobs.LogsAsync(run, Ct));
        Assert.True(await jobs.StatusAsync(run, Ct) == "succeeded", logs);
        if (dispatch)
        {
            var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
            for (var i = 0; i < 200 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; i++)
            {
            }
        }

        return logs;
    }

    private async Task<(bool Assigned, int Stops)> DayAsync(Guid user, Guid employment, DateOnly day)
    {
        var journey = await JourneyAsync(user, employment, day);
        Assert.True(journey.Status == HttpStatusCode.OK, journey.Body);
        return (journey.Json.GetProperty("days")[0].GetProperty("assigned").GetBoolean(), Stops(journey).Count);
    }

    private Task<Answer> RejectAsync(Guid user, Guid request) => _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/reject", new { reason = "not needed" }, Ct);

    private async Task<Guid> SecondUnitAsync(LocationRig r)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by)
            select $1, company_id, $2, '{"en":"Meter unit","ur":"میٹر یونٹ"}', unit_type_id, now(), created_by, now(), updated_by from org.org_units where id = $3
            """, Ct, id, "U" + Guid.NewGuid().ToString("N")[..8], r.Org.Place.OrgUnit);
        return id;
    }

    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Fact]
    public async Task CR_199_R_1993_M1_a_corrected_detail_or_a_backdated_transfer_neither_opens_nor_closes_a_day_that_is_over()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        await _h.ExecAsync("update hrm.employments set employee_type = 'contract' where id = $1", Ct, r.ManagerEmployment);
        var unit = await SecondUnitAsync(r);
        var (there, _) = await r.Org.HireAsync("employee", r.ManagerEmployment, (unit, r.Org.Place.Branch));
        var day = r.FirstDay.AddDays(1);
        foreach (var body in new[] { ByRule(r, day, RuleOf("employee_type", "contract")), new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = unit, validFrom = Iso(day) } })
        {
            var made = await _h.PostAsync(r.Org.Hr, Assignments, body, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        }

        // Day 1 begins: who is covered is written down once. The employee is permanent and in another unit, so their punch is nobody's to look at.
        r.ClockTo(1, "06:00");
        await RecordDayAsync();
        Assert.Contains("company days recorded: 0", await RecordDayAsync(), StringComparison.Ordinal);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.field_journey_day_people p join hrm.field_journey_days d on d.id = p.day_id where d.company_id = $1 and d.work_date = $2", r.Org.Company, day));
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", LocationRig.North(20m))).Status);
        Assert.Equal((false, 0), await DayAsync(r.ManagerUser, r.Employment, day));

        // Day 3: the employee type is corrected to contract, and a transfer into the unit is entered with day 1 as its date; the manager's own type is corrected the other way.
        r.ClockTo(3, "09:00");
        await _h.ExecAsync("update hrm.employments set employee_type = 'contract' where id = $1", Ct, r.Employment);
        await _h.ExecAsync("update hrm.employment_assignments set org_unit_id = $2 where employment_id = $1", Ct, r.Employment, unit);
        await _h.ExecAsync("update hrm.employments set employee_type = 'permanent' where id = $1", Ct, r.ManagerEmployment);
        await _h.ExecAsync("update hrm.employment_assignments set org_unit_id = $2 where employment_id = $1", Ct, there, r.Org.Place.OrgUnit);
        Assert.Equal((false, 0), await DayAsync(r.ManagerUser, r.Employment, day)); // before the review: assigned, one stop shown
        Assert.False((await _h.GetAsync(r.User, $"{Root}/my-journey?date={Iso(day)}", Ct)).Json.GetProperty("assigned").GetBoolean());
        Assert.True((await DayAsync(r.BossUser, r.ManagerEmployment, day)).Assigned); // and a day rightly shown stays explained
        Assert.True((await DayAsync(r.ManagerUser, there, day)).Assigned);
        var people = await _h.GetAsync(r.ManagerUser, $"{Root}/journeys/people?companyId={r.Org.Company}&date={Iso(day)}", Ct);
        Assert.Equal([there], people.Json.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("employmentId").GetGuid()));

        // A whole day the worker missed (day 2) is not worked out from today's details: a rule or a unit covers nobody on it. Today follows the details of today, recorded or not.
        Assert.False((await DayAsync(r.ManagerUser, r.Employment, r.FirstDay.AddDays(2))).Assigned);
        Assert.True((await DayAsync(r.ManagerUser, r.Employment, r.FirstDay.AddDays(3))).Assigned);
        await RecordDayAsync();
        await _h.ExecAsync("update hrm.employments set employee_type = 'permanent' where id = $1", Ct, r.Employment);
        await _h.ExecAsync("update hrm.employment_assignments set org_unit_id = $2 where employment_id = $1", Ct, r.Employment, r.Org.Place.OrgUnit);
        Assert.True((await DayAsync(r.ManagerUser, r.Employment, r.FirstDay.AddDays(3))).Assigned);

        // The record itself cannot be rewritten.
        Assert.Equal("ER001", (await RefusedAsync("delete from hrm.field_journey_day_people where employment_id = $1", r.Employment)).SqlState);
        Assert.Equal("ER001", (await RefusedAsync("update hrm.field_journey_days set work_date = work_date + 1 where company_id = $1", r.Org.Company)).SqlState);
    }

    [Trait("Requirement", "FR-HRM-PRV-06")]
    [Fact]
    public async Task CR_199_R_1998_L5_a_person_is_told_when_their_journeys_start_change_and_end_and_no_notice_holds_a_position()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        var id = (await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment)).GetProperty("id").GetGuid();
        Task<long> Told(string title) => CountAsync("select count(*) from ntf.in_app_items where user_id = $1 and title = $2", r.User, title);
        Task<long> Others() => CountAsync("select count(*) from ntf.in_app_items where user_id = $1 and title like 'Your field journeys%'", r.ManagerUser);

        await RecordDayAsync(dispatch: true); // the day before: nothing runs yet, and no empty day is written
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.field_journey_days where company_id = $1", r.Org.Company));
        r.ClockTo(1, "06:00");
        await RecordDayAsync(dispatch: true);
        r.ClockTo(1, "06:30");
        await RecordDayAsync(dispatch: true);
        Assert.Equal((1L, 0L), (await Told("Your field journeys start today"), await Others()));

        var changed = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/change", Named(r, r.FirstDay.AddDays(2), rowVersion: 1, employments: [r.Employment, r.ManagerEmployment]), Ct);
        Assert.True(changed.Status == HttpStatusCode.Created, changed.Body);
        r.ClockTo(2, "06:00");
        await RecordDayAsync(dispatch: true);
        Assert.Equal((1L, 1L), (await Told("Your field journeys have changed"), await Others()));

        var ended = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{changed.Json.GetProperty("id").GetGuid()}/end", new { validTo = Iso(r.FirstDay.AddDays(3)), rowVersion = 1 }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        r.ClockTo(3, "06:00");
        await RecordDayAsync(dispatch: true);
        r.ClockTo(4, "06:00");
        await RecordDayAsync(dispatch: true);
        Assert.Equal((1L, 1L, 1L), (await Told("Your field journeys start today"), await Told("Your field journeys have changed"), await Told("Your field journeys have ended")));
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.field_journey_days where company_id = $1", r.Org.Company)); // nothing runs any more: day 4 is not written
        var payload = await _h.ScalarAsync<string>("select string_agg(payload::text, ' ') from hrm.outbox_messages where event_type like 'hrm.field_journey.%'", Ct);
        Assert.DoesNotContain("latitude", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(r.Site.ToString(), payload, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1994_R_1997_somebody_any_running_or_planned_version_covers_neither_changes_ends_approves_nor_rejects()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 2);
        var (covered, coveredUser) = await r.Org.HireAsync("hr_admin");
        var first = (await AssignedAsync(r, r.FirstDay.AddDays(1), covered)).GetProperty("id").GetGuid();
        r.ClockTo(2, "09:00");
        var today = r.FirstDay.AddDays(2);

        // The planned next version is without them; the running one still covers them, and an end or a change of the planned one would cut it short.
        var next = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{first}/change", Named(r, today.AddDays(20), rowVersion: 1, employments: r.Employment), Ct);
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);
        var planned = next.Json.GetProperty("id").GetGuid();
        foreach (var attempt in new[]
        {
            await _h.PostAsync(coveredUser, $"{Assignments}/{planned}/end", new { validTo = Iso(today.AddDays(1)), rowVersion = 1 }, Ct),
            await _h.PostAsync(coveredUser, $"{Assignments}/{planned}/change", Named(r, today.AddDays(1), rowVersion: 1, employments: r.Employment), Ct),
        })
        {
            Assert.True(attempt.Status == HttpStatusCode.Forbidden, attempt.Body);
            Assert.Contains("errors.hrm.field_journey.own", attempt.Body, StringComparison.Ordinal);
        }

        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where id = $1 and valid_to = $2", first, today.AddDays(20)));

        // A change that waits for a second person: they neither approve nor reject it, though it does not name them.
        var held = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{planned}/change", Named(r, today.AddDays(1), rowVersion: 1, employments: [r.Employment, r.ManagerEmployment, (await r.Org.HireAsync()).Employment]), Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        foreach (var decided in new[] { await ApproveAsync(coveredUser, request), await RejectAsync(coveredUser, request) })
        {
            Assert.True(decided.Status == HttpStatusCode.Forbidden, decided.Body);
            Assert.Contains("errors.hrm.field_journey.own_approval", decided.Body, StringComparison.Ordinal);
        }

        // Nor do they reject a request that would newly cover them. Somebody it does not concern may.
        var (newcomer, newcomerUser) = await r.Org.HireAsync("hr_admin");
        var other = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, today.AddDays(1), employments: [newcomer, r.Employment, r.ManagerEmployment]), Ct);
        Assert.Equal(HttpStatusCode.Accepted, other.Status);
        var about = other.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await RejectAsync(newcomerUser, about)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from iam.maker_checker_requests where id = $1 and status = 'pending'", about));
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.OK, (await RejectAsync(second, about)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(second, request)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where id = $1 and valid_to = $2", first, today.AddDays(1)));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1995_M3_the_second_person_and_the_list_read_what_the_rule_says_and_that_it_is_a_change()
    {
        var r = await LocationRig.CreateAsync(_h);
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        async Task<Dictionary<string, JsonElement>> DetailsAsync(Guid request)
        {
            var pending = await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct);
            return pending.Json.GetProperty("toDecide").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == request).GetProperty("details").EnumerateArray().ToDictionary(d => d.GetProperty("label").GetString()!, d => d.Clone());
        }

        var rule = new
        {
            conditions = new object[]
            {
                new { attribute = "employee_type", @operator = "in", values = new[] { "permanent", "contract" } },
                new { attribute = "unit", @operator = "equals", values = new[] { r.Org.Place.OrgUnit }, subUnits = true },
            },
        };
        var held = await _h.PostAsync(r.Org.Hr, Assignments, ByRule(r, r.FirstDay.AddDays(1), rule), Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        var details = await DetailsAsync(request);
        var types = details["hrm.field_journey.rule.employee_type.in"].GetProperty("names");
        Assert.Equal("Permanent, Contract", types.GetProperty("en").GetString());
        Assert.DoesNotContain("Permanent", types.GetProperty("ur").GetString(), StringComparison.Ordinal);
        var unitName = await _h.ScalarAsync<string>("select name_i18n->>'en' from org.org_units where id = $1", Ct, r.Org.Place.OrgUnit);
        Assert.Equal(unitName, details["hrm.field_journey.rule.unit_and_below.equals"].GetProperty("names").GetProperty("en").GetString());
        Assert.DoesNotContain("hrm.field_journey.detail.changes", details.Keys);

        // Afterwards anybody who keeps the assignments reads it in the list; a change says that it is one, of what, and how many people it had.
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(second, request)).Status);
        var row = (await _h.GetAsync(r.Org.Hr, $"{Assignments}?companyId={r.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(["hrm.field_journey.rule.employee_type.in", "hrm.field_journey.rule.unit_and_below.equals"], row.GetProperty("ruleWords").EnumerateArray().Select(w => w.GetProperty("label").GetString()));
        var change = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{row.GetProperty("id").GetGuid()}/change", ByRule(r, r.FirstDay.AddDays(1), RuleOf("employee_type", "permanent"), row.GetProperty("rowVersion").GetInt64()), Ct);
        Assert.True(change.Status == HttpStatusCode.Accepted, change.Body);
        details = await DetailsAsync(change.Json.GetProperty("requestId").GetGuid());
        Assert.Equal(Iso(r.FirstDay.AddDays(1)), details["hrm.field_journey.detail.changes"].GetProperty("date").GetString());
        Assert.Equal(row.GetProperty("peopleCount").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture), details["hrm.field_journey.detail.people_before"].GetProperty("text").GetString());
        Assert.Contains("hrm.field_journey.rule.employee_type.equals", details.Keys);
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Fact]
    public async Task CR_199_L2_a_position_needs_an_evidence_scope_over_the_person_and_a_task_title_needs_the_right_to_read_their_tasks()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 5);
        await AssignedAsync(r, r.FirstDay.AddDays(1), r.Employment);
        r.ClockTo(1, "09:00");
        var day = r.FirstDay.AddDays(1);
        var at = LocationRig.North(23m);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", at)).Status);
        _h.Clock.Advance(TimeSpan.FromMinutes(20));
        var (task, title) = await TaskAsync(r);
        await StartAsync(r, task, LocationRig.North(24m));

        // Everybody's journeys, but only their own evidence and their own tasks.
        var narrow = await _h.RoleAsync(Ct, ["hrm.field_journeys.read", "hrm.location_evidence.read", "hrm.tasks.read"], [("hrm.field_journeys", "all"), ("hrm.location_evidence", "own"), ("hrm.tasks", "own")]);
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, narrow, null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(viewer, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        var journey = await JourneyAsync(viewer, r.Employment, day);
        Assert.True(journey.Status == HttpStatusCode.OK, journey.Body);
        Assert.Equal(("site", 2), (journey.Text("precision"), Stops(journey).Count));
        Assert.DoesNotContain(Num(at.Lat), journey.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(viewer, r.Employment, day, "&precision=exact")).Status);
        Assert.False(string.IsNullOrEmpty(Stops(journey)[1].GetProperty("taskNo").GetString()));
        Assert.Equal(JsonValueKind.Null, Stops(journey)[1].GetProperty("taskTitle").ValueKind);
        Assert.DoesNotContain(title, journey.Body, StringComparison.Ordinal);

        // S1.81c (R-1929): a role with both permissions over everybody that masks personal fields, as the four masked roles do, sees no position either.
        var masking = await _h.RoleAsync(Ct, ["hrm.field_journeys.read", "hrm.location_evidence.read"], [("*", "all")], [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden")]);
        var masked = await _h.UserAsync(Ct);
        await _h.AssignAsync(masked, masking, null, _h.Today.AddDays(-1), null, Ct);
        _ = await _h.PostAsync(masked, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        journey = await JourneyAsync(masked, r.Employment, day);
        Assert.True(journey.Status == HttpStatusCode.OK, journey.Body);
        Assert.Equal(("site", 2), (journey.Text("precision"), Stops(journey).Count));
        Assert.DoesNotContain(Num(at.Lat), journey.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(masked, r.Employment, day, "&precision=grid")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(masked, r.Employment, day, "&precision=exact")).Status);

        // A second role that shows positions on the viewer's own record only opens nobody else's: judged person by person, not by the best role of the company.
        await _h.AssignAsync(masked, await _h.RoleAsync(Ct, ["hrm.location_evidence.read"], [("*", "own")]), null, _h.Today.AddDays(-1), null, Ct);
        journey = await JourneyAsync(masked, r.Employment, day);
        Assert.True(journey.Status == HttpStatusCode.OK, journey.Body);
        Assert.Equal("site", journey.Text("precision"));
        Assert.Equal(HttpStatusCode.Forbidden, (await JourneyAsync(masked, r.Employment, day, "&precision=grid")).Status);

        // The shipped auditor reads no journey at all: its pattern hrm.*.read would match this permission too, so the role excludes it (R-1920, R-1927).
        var auditor = await JourneyAsync(await _h.UserAsync(Ct, null, "auditor"), r.Employment, day);
        Assert.True(auditor.Status == HttpStatusCode.Forbidden, $"{auditor.Status} {auditor.Body}");

        // The exact position is class restricted (review S1.81c M1): a role that shows personal but hides restricted fields gets the map cell, never the position.
        async Task<Guid> WithRulesAsync(string restricted)
        {
            var role = await _h.RoleAsync(Ct, ["hrm.field_journeys.read", "hrm.location_evidence.read"], [("*", "all")], [("*", "class:personal", "read_only"), ("*", "class:restricted", restricted)]);
            var user = await _h.UserAsync(Ct);
            await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(user, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
            return user;
        }

        var gridOnly = await WithRulesAsync("hidden");
        journey = await JourneyAsync(gridOnly, r.Employment, day);
        Assert.True(journey.Status == HttpStatusCode.OK, journey.Body);
        Assert.Equal("grid", journey.Text("precision"));
        Assert.False(journey.Json.GetProperty("exact").GetBoolean());
        Assert.Contains(Stops(journey), s => s.GetProperty("cell").ValueKind == JsonValueKind.String);
        Assert.DoesNotContain(Num(at.Lat), journey.Body, StringComparison.Ordinal);
        var exact = await JourneyAsync(gridOnly, r.Employment, day, "&precision=exact");
        Assert.True(exact.Status == HttpStatusCode.Forbidden, $"{exact.Status} {exact.Body}");
        Assert.DoesNotContain(Num(at.Lat), exact.Body, StringComparison.Ordinal);

        exact = await JourneyAsync(await WithRulesAsync("read_only"), r.Employment, day, "&precision=exact");
        Assert.True(exact.Status == HttpStatusCode.OK, exact.Body);
        Assert.True(exact.Json.GetProperty("exact").GetBoolean());
        Assert.Contains(Num(at.Lat), exact.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_L2_an_approval_checks_the_maker_and_the_changed_version_again_and_a_maker_names_only_people_they_may_read()
    {
        var r = await LocationRig.CreateAsync(_h);
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        var tomorrow = r.FirstDay.AddDays(1);

        // The maker becomes one of the rule's people while the request waits: it can no longer be approved.
        var held = await _h.PostAsync(r.Org.Hr, Assignments, ByRule(r, tomorrow, RuleOf("employee_type", "permanent")), Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var (joined, joinedUser) = await r.Org.HireAsync();
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, r.Org.Hr, joined);
        var refused = await ApproveAsync(second, held.Json.GetProperty("requestId").GetGuid());
        Assert.True(refused.Status == HttpStatusCode.Forbidden, refused.Body);
        Assert.Contains("errors.hrm.field_journey.own", refused.Body, StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, joinedUser, joined);

        // An approver the changed version covers, though the change leaves them out.
        var (covered, coveredUser) = await r.Org.HireAsync("hr_admin");
        var first = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: covered), Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(second, first.Json.GetProperty("requestId").GetGuid())).Status);
        var id = await _h.ScalarAsync<Guid>("select journey_id from hrm.field_journey_members where employment_id = $1", Ct, covered);
        var change = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{id}/change", Named(r, tomorrow, rowVersion: 1, employments: r.Employment), Ct);
        Assert.True(change.Status == HttpStatusCode.Accepted, change.Body);
        Assert.Contains("errors.hrm.field_journey.own_approval", (await ApproveAsync(coveredUser, change.Json.GetProperty("requestId").GetGuid())).Body, StringComparison.Ordinal);

        // Somebody the maker may not read is answered like somebody who does not exist.
        var role = await _h.RoleAsync(Ct, ["hrm.field_journeys.manage", "hrm.employments.read"], [("hrm.field_journeys", "all"), ("hrm.employments", "own")]);
        var maker = await _h.UserAsync(Ct);
        await _h.AssignAsync(maker, role, null, _h.Today.AddDays(-1), null, Ct);
        var unseen = await _h.PostAsync(maker, Assignments, Named(r, tomorrow, employments: r.Employment), Ct);
        Assert.True(unseen.Status == HttpStatusCode.BadRequest, unseen.Body);
        Assert.Contains("errors.hrm.field_journey.employee_unknown", unseen.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CR_199_R_1996_L4_the_database_refuses_a_withdrawal_of_a_version_that_has_begun_and_an_end_in_the_past()
    {
        var r = await LocationRig.CreateAsync(_h);
        async Task<Guid> RunningAsync(int daysAgo)
        {
            var id = Guid.CreateVersion7();
            await _h.ExecAsync("""
                insert into hrm.field_journeys (id, company_id, series_id, version_no, target_kind, people_count, valid_from, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $1, 1, 'employees', 1, (now() at time zone 'UTC')::date - $4::int, now(), $3, now(), $3)
                """, Ct, id, r.Org.Company, r.Org.Hr, daysAgo);
            return id;
        }

        var running = await RunningAsync(30);
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("update hrm.field_journeys set withdrawn_at = now(), withdrawn_by = $2 where id = $1", running, r.Org.Hr)).ConstraintName);
        Assert.Equal("ck_field_journeys_rules", (await RefusedAsync("update hrm.field_journeys set valid_to = (now() at time zone 'UTC')::date - 20 where id = $1", running)).ConstraintName);
        await _h.ExecAsync("update hrm.field_journeys set valid_to = (now() at time zone 'UTC')::date + 1, updated_at = now() where id = $1", Ct, running); // an end from tomorrow
        await _h.ExecAsync("update hrm.field_journeys set withdrawn_at = now(), withdrawn_by = $2 where id = $1", Ct, await RunningAsync(-3), r.Org.Hr); // one that has not begun
    }
}
