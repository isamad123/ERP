#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Learning;

/// <summary>
/// Mandatory training, certifications and learning reports of slice S1.50b through the real API pipeline, the real access engine and a real PostgreSQL: FR-HRM-LND-04
/// (rules make required-training items for the right people with due dates, a learning record meets an item, a repeating rule starts the next round, reminders and the
/// overdue notice go once, HR waives with a reason and never for itself, compliance by unit), FR-HRM-LND-05 (certifications with their expiry state, a renewal replaces the
/// old one, expiry reminders once per stage) and the reports (hours and cost, compliance, expiring), inside the caller's data scope. Company dates come from the
/// Asia/Karachi harness clock.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TrainingTests(TenancyFixture fx) : IAsyncLifetime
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

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) Place, (Guid OrgUnit, Guid Branch) Other, Guid Hr, Guid Approver, Guid Approver2);

    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var hr = await _h.UserAsync(Ct);
        var every = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var approver2 = await _h.UserAsync(Ct, null, "hr_admin");
        return new Org(company, await _h.PlaceAsync(company, Ct), await _h.PlaceAsync(company, Ct), hr, approver, approver2);
    }

    private async Task<(Guid Employment, Guid User)> HireAsync(Org o, Guid? manager = null, string role = "employee", (Guid OrgUnit, Guid Branch)? place = null, DateOnly? joined = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var where = place ?? o.Place;
        var answer = await _h.PostAsync(o.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = o.Company, employeeType = "permanent", joiningDate = Iso(joined ?? Today.AddYears(-1)),
            assignment = new { orgUnitId = where.OrgUnit, branchId = where.Branch, title = "Officer", managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var employment = answer.Json.GetProperty("id").GetGuid();
        var user = await _h.UserAsync(Ct, null, role);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        return (employment, user);
    }

    private async Task<Guid> CourseAsync(Org o, decimal? cost = 0m, string? awards = null, int? validMonths = null)
    {
        var created = await _h.PostAsync(o.Hr, "/api/hrm/courses", new
        {
            companyId = o.Company, code = Code("CRS"), nameI18n = new { en = "Fire safety", ur = "آگ سے حفاظت" }, delivery = "classroom", provider = "Academy", durationHours = 8m, costPerParticipant = cost, currencyCode = "PKR",
            awardsCertification = awards, certificationValidMonths = validMonths, isActive = true,
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        return created.Json.GetProperty("id").GetGuid();
    }

    private static object EveryoneIn(Guid unit) => new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { unit } } } };

    private async Task<(Guid Id, JsonElement Body)> RuleAsync(Org o, Guid course, object rule, int days = 30, int? repeatMonths = null, DateOnly? startsOn = null)
    {
        var made = await _h.PostAsync(o.Hr, Learning + "/training-rules", new { companyId = o.Company, courseId = course, appliesRule = rule, dueWithinDays = days, recurrenceMonths = repeatMonths, startsOn = startsOn is { } s ? Iso(s) : null }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return (made.Json.GetProperty("id").GetGuid(), made.Json);
    }

    private async Task<List<JsonElement>> ItemsAsync(Guid asUser, Guid rule)
    {
        var got = await _h.GetAsync(asUser, $"{Learning}/requirements?ruleId={rule}&limit=500", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return [.. got.Json.GetProperty("requirements").EnumerateArray()];
    }

    private static async Task RunDailyAsync(JobRig rig)
    {
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.training_daily", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        // The run itself must succeed (a failed run leaves the earlier state in place and would hide a fault from the assertions that follow).
        Assert.Equal("succeeded", await rig.ScalarAsync<string>("select r.status from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.training_daily' order by r.created_at desc limit 1", Ct));
    }

    private Task<long> OutboxAsync(string type, Guid aggregate) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, aggregate);

    private async Task AddRecordAsync(Org o, Guid employment, Guid course, DateOnly completedOn, string outcome = "passed", DateOnly? expiresOn = null, decimal? hours = 8m)
    {
        var added = await _h.PostAsync(o.Hr, Learning + "/records", new { employmentId = employment, courseId = course, title = "Fire safety", completedOn = Iso(completedOn), outcome, hours, expiresOn = expiresOn is { } e ? Iso(e) : null }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
    }

    // ------------------------------------------------------------------ FR-HRM-LND-04

    [Fact]
    public async Task S150b_FR_HRM_LND_04_a_rule_makes_an_item_for_each_person_it_matches_with_the_due_date_from_the_rule_start_and_a_new_joiner_gets_one_from_the_daily_job()
    {
        var o = await OrgAsync();
        var (inUnit, userIn) = await HireAsync(o);
        var (_, userOut) = await HireAsync(o, place: o.Other);
        var course = await CourseAsync(o);
        var (rule, made) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 30);
        Assert.Equal(1, made.GetProperty("created").GetInt32());

        var items = await ItemsAsync(o.Hr, rule);
        var item = Assert.Single(items);
        Assert.Equal(inUnit, item.GetProperty("employmentId").GetGuid());
        Assert.Equal(Iso(Today.AddDays(30)), item.GetProperty("dueDate").GetString());
        Assert.Equal("due", item.GetProperty("status").GetString());
        Assert.Equal(course, item.GetProperty("courseId").GetGuid());

        // An employee sees only their own items; the person outside the rule has none.
        var mine = await _h.GetAsync(userIn, Learning + "/my/requirements", Ct);
        Assert.Equal(1, mine.Json.GetProperty("requirements").GetArrayLength());
        Assert.Equal(0, (await _h.GetAsync(userOut, Learning + "/my/requirements", Ct)).Json.GetProperty("requirements").GetArrayLength());

        // A joiner counts from the joining date; the daily job makes the item, and a second run adds nothing.
        var (joiner, _) = await HireAsync(o, joined: Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig);
        await RunDailyAsync(rig);
        var after = await ItemsAsync(o.Hr, rule);
        Assert.Equal(2, after.Count);
        Assert.Equal(Iso(Today.AddDays(30)), after.Single(i => i.GetProperty("employmentId").GetGuid() == joiner).GetProperty("dueDate").GetString());

        // Only HR with the right makes rules; a rule that names a unit that does not exist is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(userIn, Learning + "/training-rules", new { companyId = o.Company, courseId = course, appliesRule = EveryoneIn(o.Place.OrgUnit), dueWithinDays = 5 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Learning + "/training-rules", new { companyId = o.Company, courseId = course, appliesRule = EveryoneIn(Guid.NewGuid()), dueWithinDays = 5 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Learning + "/training-rules", new { companyId = o.Company, courseId = course, appliesRule = EveryoneIn(o.Place.OrgUnit), dueWithinDays = -1 }, Ct)).Status);
    }

    [Fact]
    public async Task S150b_FR_HRM_LND_04_a_learning_record_meets_the_item_an_older_record_does_not_and_a_repeating_rule_starts_the_next_round_once()
    {
        var o = await OrgAsync();
        var (e1, _) = await HireAsync(o);
        var (e2, _) = await HireAsync(o);
        var course = await CourseAsync(o);
        await AddRecordAsync(o, e2, course, Today.AddDays(-10)); // before the rule's start: does not count
        var (rule, _) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 30, repeatMonths: 12);
        await AddRecordAsync(o, e1, course, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig);
        await RunDailyAsync(rig);

        var items = await ItemsAsync(o.Hr, rule);
        var first = items.Where(i => i.GetProperty("employmentId").GetGuid() == e1).OrderBy(i => i.GetProperty("dueDate").GetString(), StringComparer.Ordinal).ToList();
        Assert.Equal(2, first.Count);
        Assert.Equal("completed", first[0].GetProperty("status").GetString());
        Assert.Equal(Iso(Today), first[0].GetProperty("completedOn").GetString());
        Assert.Equal(Iso(Today.AddMonths(12)), first[1].GetProperty("dueDate").GetString());
        Assert.Equal("due", first[1].GetProperty("status").GetString());
        var other = Assert.Single(items, i => i.GetProperty("employmentId").GetGuid() == e2);
        Assert.Equal("due", other.GetProperty("status").GetString());
    }

    [Fact]
    public async Task S150b_FR_HRM_LND_04_reminders_go_before_and_on_the_due_date_HR_is_told_once_when_it_is_overdue_and_a_met_item_is_left_alone()
    {
        var o = await OrgAsync();
        var manager = await HireAsync(o, role: "line_manager");
        var (employment, user) = await HireAsync(o, manager.Employment);
        var course = await CourseAsync(o);
        var (rule, _) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 3);
        var item = (await ItemsAsync(o.Hr, rule)).First(i => i.GetProperty("employmentId").GetGuid() == employment).GetProperty("id").GetGuid();
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);

        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.training.due", item)); // 3 days left: the 7-day stage
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.training.due", item)); // once for the stage
        Assert.Equal(user.ToString(), await _h.ScalarAsync<string>("select payload->>'employee_user_id' from hrm.outbox_messages where event_type = 'hrm.training.due' and aggregate_id = $1", Ct, item));
        Assert.Equal(manager.User.ToString(), await _h.ScalarAsync<string>("select payload->>'manager_user_id' from hrm.outbox_messages where event_type = 'hrm.training.due' and aggregate_id = $1", Ct, item));
        _h.Clock.Advance(TimeSpan.FromDays(3));
        await RunDailyAsync(rig);
        Assert.Equal(2, await OutboxAsync("hrm.training.due", item)); // the day itself
        Assert.Equal(0, await OutboxAsync("hrm.training.overdue", item));
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunDailyAsync(rig);
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.training.overdue", item)); // HR is told once
        var listed = (await ItemsAsync(o.Hr, rule)).Single(i => i.GetProperty("id").GetGuid() == item);
        Assert.Equal("overdue", listed.GetProperty("status").GetString());
        Assert.Equal(1, listed.GetProperty("daysOverdue").GetInt32());

        // It shows on the HR workspace; once the course is done nothing more is sent.
        var workspace = await _h.GetAsync(o.Hr, "/api/hrm/workspaces/hr?source=training", Ct);
        Assert.Contains(workspace.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == item.ToString());
        await AddRecordAsync(o, employment, course, Today);
        await RunDailyAsync(rig);
        Assert.Equal("completed", (await ItemsAsync(o.Hr, rule)).Single(i => i.GetProperty("id").GetGuid() == item).GetProperty("status").GetString());
        _h.Clock.Advance(TimeSpan.FromDays(10));
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.training.overdue", item));
        Assert.Equal(2, await OutboxAsync("hrm.training.due", item));
    }

    [Fact]
    public async Task S150b_FR_HRM_LND_04_HR_waives_an_item_with_a_reason_never_its_own_and_switching_a_rule_off_waives_what_is_open()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        var (hrEmployment, _) = await HireAsync(o);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, o.Hr, hrEmployment);
        var course = await CourseAsync(o);
        var (rule, _) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 30);
        var items = await ItemsAsync(o.Hr, rule);
        var mine = items.Single(i => i.GetProperty("employmentId").GetGuid() == employment).GetProperty("id").GetGuid();
        var hrs = items.Single(i => i.GetProperty("employmentId").GetGuid() == hrEmployment).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"{Learning}/requirements/{mine}/waive", new { reason = "I do not need it" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Learning}/requirements/{mine}/waive", new { reason = " " }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(o.Hr, $"{Learning}/requirements/{hrs}/waive", new { reason = "mine" }, Ct)).Status); // FR-XM-32
        var done = await _h.PostAsync(o.Hr, $"{Learning}/requirements/{mine}/waive", new { reason = "Covered by an equal course" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("waived", await _h.ScalarAsync<string>("select status from hrm.training_requirements where id = $1", Ct, mine));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Learning}/requirements/{mine}/waive", new { reason = "again" }, Ct)).Status);

        var off = await _h.PostAsync(o.Hr, $"{Learning}/training-rules/{rule}/deactivate", new { }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.Equal(1, off.Json.GetProperty("waived").GetInt32());
        Assert.Equal("rule_deactivated", await _h.ScalarAsync<string>("select waived_reason from hrm.training_requirements where id = $1", Ct, hrs));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Learning}/training-rules/{rule}/apply", new { }, Ct)).Status);
    }

    [Fact]
    public async Task S150b_FR_HRM_LND_04_the_compliance_report_counts_the_rows_the_list_shows_by_unit_and_a_manager_sees_only_the_team()
    {
        var o = await OrgAsync();
        var manager = await HireAsync(o, role: "line_manager");
        var (a1, _) = await HireAsync(o, manager.Employment);
        var (a2, _) = await HireAsync(o, manager.Employment);
        await HireAsync(o, place: o.Other);
        var course = await CourseAsync(o);
        var (rule, _) = await RuleAsync(o, course, new { conditions = new[] { new { attribute = "employee_type", @operator = "equals", values = new[] { "permanent" } } } }, 2);
        await AddRecordAsync(o, a1, course, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig);
        _h.Clock.Advance(TimeSpan.FromDays(5)); // a2 and b1 are now overdue
        await RunDailyAsync(rig);

        var report = await _h.GetAsync(o.Hr, Learning + "/reports/compliance", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var unitA = report.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Place.OrgUnit);
        Assert.Equal(1, unitA.GetProperty("completed").GetInt32()); // a1; the manager and a2 are overdue
        Assert.Equal(2, unitA.GetProperty("overdue").GetInt32());
        Assert.Equal("33.33", unitA.GetProperty("compliancePct").GetString());
        var listedA = (await ItemsAsync(o.Hr, rule)).Where(i => i.GetProperty("unitId").ValueKind == JsonValueKind.String && i.GetProperty("unitId").GetGuid() == o.Place.OrgUnit).ToList();
        Assert.Equal(listedA.Count, unitA.GetProperty("completed").GetInt32() + unitA.GetProperty("due").GetInt32() + unitA.GetProperty("overdue").GetInt32() + unitA.GetProperty("waived").GetInt32());
        var unitB = report.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Other.OrgUnit);
        Assert.Equal(1, unitB.GetProperty("overdue").GetInt32());
        Assert.Equal("0", unitB.GetProperty("compliancePct").GetString());
        Assert.Equal(1, unitB.GetProperty("overdueEmployees").GetInt32());

        // The manager reads the team only (the same rows in the list and the report).
        var team = await ItemsAsync(manager.User, rule);
        Assert.Equal(new[] { a1, a2 }.Order().ToList(), team.Select(i => i.GetProperty("employmentId").GetGuid()).Order().ToList());
        var teamReport = await _h.GetAsync(manager.User, Learning + "/reports/compliance", Ct);
        Assert.Equal(team.Count, teamReport.Json.GetProperty("totals").GetProperty("completed").GetInt32() + teamReport.Json.GetProperty("totals").GetProperty("due").GetInt32() + teamReport.Json.GetProperty("totals").GetProperty("overdue").GetInt32() + teamReport.Json.GetProperty("totals").GetProperty("waived").GetInt32());
    }

    /// <summary>B165 (G34, R-3875): everybody trained and renewals ahead is 100 percent; a person counts once per rule, by the round in force today.</summary>
    [Fact]
    public async Task G34_FR_HRM_LND_04_the_report_counts_a_person_once_per_rule_and_a_renewal_that_is_not_due_yet_beside_the_trained()
    {
        var o = await OrgAsync();
        var (e1, _) = await HireAsync(o);
        var (e2, _) = await HireAsync(o);
        var course = await CourseAsync(o);
        var (rule, _) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 30, repeatMonths: 12);
        await AddRecordAsync(o, e1, course, Today);
        await AddRecordAsync(o, e2, course, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig); // the next rounds of both begin

        async Task<JsonElement> RowAsync() => (await _h.GetAsync(o.Hr, Learning + "/reports/compliance", Ct)).Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Place.OrgUnit);
        void Is(JsonElement row, int trained, int ahead, int due, int overdue, string percent) =>
            Assert.Equal((trained, ahead, due, overdue, percent), (row.GetProperty("completed").GetInt32(), row.GetProperty("renewalAhead").GetInt32(), row.GetProperty("due").GetInt32(), row.GetProperty("overdue").GetInt32(), row.GetProperty("compliancePct").GetString()!));
        Is(await RowAsync(), 2, 2, 0, 0, "100");
        var open = (await ItemsAsync(o.Hr, rule)).Where(i => i.GetProperty("status").GetString() == "due").ToList();
        Assert.Equal(2, open.Count);
        Assert.All(open, i => Assert.True(i.GetProperty("renewal").GetBoolean()));
        Web.WebAnswers.Same("training-compliance", (await _h.GetAsync(o.Hr, $"{Learning}/reports/compliance?unitId={o.Place.OrgUnit}", Ct)).Json);

        // A year later e1 has renewed and e2 has not.
        _h.Clock.Advance(TimeSpan.FromDays(380));
        await AddRecordAsync(o, e1, course, Today);
        await RunDailyAsync(rig);
        Is(await RowAsync(), 1, 1, 0, 1, "50");
    }

    /// <summary>A defect found with B165: a round whose renewal is due before the first round was (a long time to finish, a short time to renew) began again every day and stopped the daily job.</summary>
    [Fact]
    public async Task G34_FR_HRM_LND_04_a_renewal_that_is_due_before_the_first_round_was_begins_once_and_the_daily_job_goes_on()
    {
        var o = await OrgAsync();
        var (e1, _) = await HireAsync(o);
        var course = await CourseAsync(o);
        var (rule, _) = await RuleAsync(o, course, EveryoneIn(o.Place.OrgUnit), 365, repeatMonths: 3);
        await AddRecordAsync(o, e1, course, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig);
        await RunDailyAsync(rig);
        await RunDailyAsync(rig);
        Assert.Equal(["completed", "due"], (await ItemsAsync(o.Hr, rule)).Select(i => i.GetProperty("status").GetString()!).Order(StringComparer.Ordinal));
    }

    // ------------------------------------------------------------------ FR-HRM-LND-05

    [Fact]
    public async Task S150b_FR_HRM_LND_05_certifications_show_their_expiry_state_a_renewal_replaces_the_old_one_and_reminders_go_once_per_stage()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        var (other, _) = await HireAsync(o);
        var expiring = await CourseAsync(o);
        var valid = await CourseAsync(o);
        var expired = await CourseAsync(o);
        await AddRecordAsync(o, employment, expiring, Today.AddDays(-340), expiresOn: Today.AddDays(20));
        await AddRecordAsync(o, employment, valid, Today.AddDays(-10), expiresOn: Today.AddDays(200));
        await AddRecordAsync(o, employment, expired, Today.AddDays(-400), expiresOn: Today.AddDays(-5));
        await AddRecordAsync(o, other, valid, Today.AddDays(-10), expiresOn: Today.AddDays(300));

        var all = (await _h.GetAsync(o.Hr, $"{Learning}/certifications?employmentId={employment}", Ct)).Json.GetProperty("certifications").EnumerateArray().ToList();
        Assert.Equal(["expired", "expiring", "valid"], all.Select(c => c.GetProperty("state").GetString()!).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(20, all.Single(c => c.GetProperty("state").GetString() == "expiring").GetProperty("daysLeft").GetInt32());
        Assert.Equal(expiring, all.Single(c => c.GetProperty("state").GetString() == "expiring").GetProperty("renewal").GetProperty("courseId").GetGuid());
        var only = (await _h.GetAsync(o.Hr, $"{Learning}/certifications?state=expiring&employmentId={employment}", Ct)).Json.GetProperty("certifications");
        Assert.Equal(1, only.GetArrayLength());
        Assert.Equal(3, (await _h.GetAsync(user, Learning + "/my/certifications", Ct)).Json.GetProperty("certifications").GetArrayLength());

        var record = only[0].GetProperty("recordId").GetGuid();
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.certification.expiring", record)); // 20 days left: the 30-day stage
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.certification.expiring", record));
        Assert.Equal(user.ToString(), await _h.ScalarAsync<string>("select payload->>'employee_user_id' from hrm.outbox_messages where event_type = 'hrm.certification.expiring' and aggregate_id = $1", Ct, record));
        _h.Clock.Advance(TimeSpan.FromDays(14)); // 6 days left: the 7-day stage
        await RunDailyAsync(rig);
        Assert.Equal(2, await OutboxAsync("hrm.certification.expiring", record));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.certification.expiring' and aggregate_id = $1", Ct, all.Single(c => c.GetProperty("state").GetString() == "expired").GetProperty("recordId").GetGuid()));

        // A renewal (a newer record with a later expiry) replaces the old one and reminds again from the start.
        await AddRecordAsync(o, employment, expiring, Today, expiresOn: Today.AddDays(40));
        var renewed = (await _h.GetAsync(o.Hr, $"{Learning}/certifications?employmentId={employment}&state=expiring", Ct)).Json.GetProperty("certifications").EnumerateArray().Single();
        Assert.NotEqual(record, renewed.GetProperty("recordId").GetGuid());
        await RunDailyAsync(rig);
        Assert.Equal(1, await OutboxAsync("hrm.certification.expiring", renewed.GetProperty("recordId").GetGuid()));
        Assert.Equal(2, await OutboxAsync("hrm.certification.expiring", record));
    }

    // ------------------------------------------------------------------ reports

    [Fact]
    public async Task S150b_FR_HRM_LND_04_the_hours_and_expiring_reports_group_by_unit_inside_the_callers_scope()
    {
        var o = await OrgAsync();
        var manager = await HireAsync(o, role: "line_manager");
        var (a, _) = await HireAsync(o, manager.Employment);
        var (b, _) = await HireAsync(o, place: o.Other);
        var course = await CourseAsync(o);
        await AddRecordAsync(o, a, course, Today.AddDays(-3), hours: 8m, expiresOn: Today.AddDays(10));
        await AddRecordAsync(o, b, course, Today.AddDays(-2), hours: 4.5m, expiresOn: Today.AddDays(-1));

        var hours = await _h.GetAsync(o.Hr, $"{Learning}/reports/hours-cost?from={Iso(Today.AddDays(-30))}&to={Iso(Today)}", Ct);
        Assert.True(hours.Status == HttpStatusCode.OK, hours.Body);
        Assert.Equal("8", hours.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Place.OrgUnit).GetProperty("hours").GetString());
        Assert.Equal("4.5", hours.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Other.OrgUnit).GetProperty("hours").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(o.Hr, $"{Learning}/reports/hours-cost?from={Iso(Today)}&to={Iso(Today.AddDays(-1))}", Ct)).Status);

        var expiring = await _h.GetAsync(o.Hr, Learning + "/reports/expiring", Ct);
        Assert.True(expiring.Status == HttpStatusCode.OK, expiring.Body);
        Assert.Equal(1, expiring.Json.GetProperty("byUnit").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Place.OrgUnit).GetProperty("expiring").GetInt32());
        Assert.Equal(1, expiring.Json.GetProperty("byUnit").EnumerateArray().Single(r => r.GetProperty("unitId").GetGuid() == o.Other.OrgUnit).GetProperty("expired").GetInt32());
        Assert.True(expiring.Json.GetProperty("rows").GetProperty("total").GetInt32() >= 2); // HR reads every company in the shared test database

        // The manager's report holds the team only; an employee reads only their own, and a user with no learning rights nothing.
        var team = await _h.GetAsync(manager.User, $"{Learning}/reports/hours-cost?from={Iso(Today.AddDays(-30))}&to={Iso(Today)}", Ct);
        Assert.Equal("8", team.Json.GetProperty("totals").GetProperty("hours").GetString());
        var (_, plain) = await HireAsync(o);
        var own = await _h.GetAsync(plain, $"{Learning}/reports/hours-cost?from={Iso(Today.AddDays(-30))}&to={Iso(Today)}", Ct);
        Assert.Equal("0", own.Json.GetProperty("totals").GetProperty("hours").GetString()); // an employee's scope is their own record only
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct), Learning + "/reports/hours-cost", Ct)).Status);
    }
}
