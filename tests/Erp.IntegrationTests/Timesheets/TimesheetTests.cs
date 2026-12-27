#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Timesheets;

/// <summary>
/// Project timesheets of slice S1.90 through the real API, access engine, workflow engine and PostgreSQL: FR-HRM-ATT-22 (project, client and task time entry with billable flag, approval and lock),
/// FR-XM-05 (an approved week never changes; a correction is a new version) and FR-XM-32 (nobody approves their own week). Days are the company's (Asia/Karachi) on the harness clock; the tests work
/// in last week, whose days are all over.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TimesheetTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Mine = "/api/hrm/my/timesheets/";
    private const string Sheets = "/api/hrm/timesheets";
    private const string Reports = "/api/hrm/timesheet-reports/";
    private const string Stale = "errors.data.concurrency_conflict";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ the rig

    private sealed record Rig(ReportOrg Org, Guid Manager, Guid ManagerUser, Guid Employment, Guid User, Guid Admin, DateOnly Monday)
    {
        public string Week => ReportOrg.Iso(Monday);

        public string Day(int n) => ReportOrg.Iso(Monday.AddDays(n));
    }

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<Rig> RigAsync(bool on = true)
    {
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await org.HireAsync("line_manager");
        await _h.AssignAsync(managerUser, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'employee'", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var (employment, user) = await org.HireAsync(manager: manager);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var monday = org.Today.AddDays(-7 - (((int)org.Today.DayOfWeek + 6) % 7));
        var rig = new Rig(org, manager, managerUser, employment, user, admin, monday);
        if (on)
        {
            await SettingAsync(rig, "hrm.att.timesheets_enabled", true);
        }

        return rig;
    }

    private async Task SettingAsync(Rig r, string key, object value)
    {
        var set = await _h.PutAsync(r.Admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = r.Org.Company, value, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private async Task<Guid> ClientAsync(Rig r, string code)
    {
        var made = await _h.PostAsync(r.Org.Approver, "/api/hrm/timesheet-clients", new { companyId = r.Org.Company, code, nameI18n = new { en = "Client " + code, ur = "گاہک " + code }, isActive = true }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> ProjectAsync(Rig r, string code, Guid? client = null, string openTo = "everyone", DateOnly? first = null, DateOnly? last = null)
    {
        var made = await _h.PostAsync(r.Org.Approver, "/api/hrm/timesheet-projects", new
        {
            companyId = r.Org.Company, code, nameI18n = new { en = "Project " + code, ur = "پروجیکٹ " + code }, clientId = client, openTo, billableDefault = true, isActive = true,
            firstDay = first is { } f ? ReportOrg.Iso(f) : null, lastDay = last is { } l ? ReportOrg.Iso(l) : null,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Answer> ChangeProjectAsync(Guid user, Guid id, Action<Dictionary<string, object?>> change)
    {
        var row = JsonSerializer.Deserialize<Dictionary<string, object?>>((await _h.GetAsync(user, $"/api/hrm/timesheet-projects/{id}", Ct)).Body)!;
        change(row);
        return await _h.PutAsync(user, $"/api/hrm/timesheet-projects/{id}", row, Ct);
    }

    private async Task<Guid> TaskAsync(Rig r, Guid project, string code)
    {
        var made = await _h.PostAsync(r.Org.Approver, "/api/hrm/timesheet-project-tasks", new { companyId = r.Org.Company, projectId = project, code, nameI18n = new { en = "Task " + code }, isActive = true }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private static object E(string date, Guid project, int minutes, bool billable = true, Guid? task = null, string? note = null) => new { date, projectId = project, taskId = task, billable, minutes, note };

    private Task<Answer> SaveAsync(Guid user, string day, long? version, bool submit, params object[] entries) => _h.PutAsync(user, Mine + day, new { rowVersion = version, entries, submit }, Ct);

    private async Task<Guid> SendAsync(Guid user, string day, long? version, params object[] entries)
    {
        var sent = await SaveAsync(user, day, version, true, entries);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        Assert.Equal("submitted", Sheet(sent).GetProperty("status").GetString());
        return Sheet(sent).GetProperty("id").GetGuid();
    }

    private static JsonElement Sheet(Answer a) => a.Json.GetProperty("sheet");

    private Task<Guid> TaskOfAsync(Guid sheet) =>
        _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, sheet);

    private async Task DecideAsync(Guid user, Guid sheet, string action, string? comment = null)
    {
        var decided = await _h.PostAsync(user, $"/api/wf/tasks/{await TaskOfAsync(sheet)}/{action}", new { comment }, Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
    }

    private static void Refused(Answer a, string key, HttpStatusCode status = HttpStatusCode.Conflict)
    {
        Assert.True(a.Status == status, a.Body);
        Assert.Contains("\"" + key + "\"", a.Body, StringComparison.Ordinal);
    }

    private async Task DatabaseRefusesAsync(string constraint, string sql, params object[] values)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));
        Assert.Equal(constraint, refused.ConstraintName);
    }

    private async Task<JsonElement> ReportAsync(Guid user, Rig r, string code, string query)
    {
        var answer = await _h.GetAsync(user, $"{Reports}{code}?companyId={r.Org.Company}&from={r.Day(0)}&to={r.Day(6)}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    // ------------------------------------------------------------------ on and off

    [Fact]
    public async Task FR_HRM_ATT_22_timesheets_are_off_until_the_company_switches_them_on_and_only_for_that_company()
    {
        var r = await RigAsync(on: false);
        async Task<bool> InMenuAsync(Guid user) => (await _h.GetAsync(user, "/api/kernel/menu", Ct)).Json.GetProperty("screens").EnumerateArray().Any(s => s.GetProperty("id").GetString() == "timesheets");
        async Task<bool> OnAsync(Guid user) => (await _h.GetAsync(user, Mine + r.Week, Ct)).Json.GetProperty("enabled").GetBoolean();
        var project = await ProjectAsync(r, Code("P"));
        var one = E(r.Day(0), project, 60);

        // The person holds roles for all companies, and another test may have switched its own company on: the menu is judged by somebody who works in this company only.
        await _h.ExecAsync("update org.companies set is_active = true where id = $1", Ct, r.Org.Company);
        var local = await _h.UserAsync(Ct);
        await _h.AssignAsync(local, await _h.RoleAsync(Ct, ["iam.self.manage", "hrm.timesheets.read"], [("*", "own")]), r.Org.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal((false, false), (await InMenuAsync(local), await OnAsync(r.User)));
        Refused(await SaveAsync(r.User, r.Week, null, false, one), "errors.hrm.timesheet.off");
        Refused(await _h.PostAsync(r.User, $"{Mine}{r.Week}/correction", new { reason = "x" }, Ct), "errors.hrm.timesheet.off");

        await SettingAsync(r, "hrm.att.timesheets_enabled", true);
        Assert.Equal((true, true), (await InMenuAsync(local), await OnAsync(r.User)));
        var sheet = await SendAsync(r.User, r.Week, null, one);

        var other = await RigAsync(on: false);
        Refused(await SaveAsync(other.User, other.Week, null, false, one), "errors.hrm.timesheet.off");

        // Off again: nothing new, nothing lost, and what was sent can still be decided.
        await SettingAsync(r, "hrm.att.timesheets_enabled", false);
        await DecideAsync(r.ManagerUser, sheet, "approve");
        Refused(await _h.PostAsync(r.User, $"{Mine}{r.Week}/correction", new { reason = "x" }, Ct), "errors.hrm.timesheet.off");
        await SettingAsync(r, "hrm.att.timesheets_enabled", true);
        Assert.Equal("approved", Sheet(await _h.GetAsync(r.User, Mine + r.Week, Ct)).GetProperty("status").GetString());
    }

    // ------------------------------------------------------------------ enter, send, decide, lock

    [Fact]
    public async Task FR_HRM_ATT_22_FR_XM_05_FR_XM_32_a_week_is_entered_sent_approved_by_the_line_manager_and_then_locked()
    {
        var r = await RigAsync();
        var client = await ClientAsync(r, Code("C"));
        var project = await ProjectAsync(r, Code("P"), client);
        var task = await TaskAsync(r, project, Code("T"));

        var first = await SaveAsync(r.User, r.Day(3), null, false, E(r.Day(0), project, 450, note: " design "), E(r.Day(1), project, 20, billable: false, task: task));
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var draft = Sheet(first);
        Assert.Equal((r.Day(0), r.Day(6), "draft", 1), (first.Json.GetProperty("weekStart").GetString(), first.Json.GetProperty("weekEnd").GetString(), draft.GetProperty("status").GetString(), draft.GetProperty("versionNo").GetInt32()));
        var entries = draft.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal([(450, true, "design"), (20, false, null)], entries.Select(e => (e.GetProperty("minutes").GetInt32(), e.GetProperty("billable").GetBoolean(), e.GetProperty("note").GetString())));
        var shown = Assert.Single(first.Json.GetProperty("projects").EnumerateArray());
        Assert.StartsWith("Client ", shown.GetProperty("clientName").GetProperty("en").GetString(), StringComparison.Ordinal);
        var id = draft.GetProperty("id").GetGuid();

        // A draft is the person's own: neither the manager nor HR sees it, in the list, by its id or in a report.
        foreach (var reader in new[] { r.ManagerUser, r.Org.Approver, r.Org.Hr })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, $"{Sheets}/{id}", Ct)).Status);
            Assert.Equal(0, (await _h.GetAsync(reader, $"{Sheets}?employmentId={r.Employment}", Ct)).Json.GetProperty("total").GetInt32());
            Assert.Equal(0, (await ReportAsync(reader, r, "hours", "&by=project&waiting=true")).GetProperty("total").GetInt32());
        }

        Refused(await SaveAsync(r.User, r.Week, null, false, E(r.Day(0), project, 1)), Stale); // opened in a second window without the draft
        var version = draft.GetProperty("rowVersion").GetInt64();
        await SendAsync(r.User, r.Week, version, E(r.Day(0), project, 450, note: "design"), E(r.Day(2), project, 60));
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.timesheet_entries where timesheet_id = $1", Ct, id));
        Refused(await SaveAsync(r.User, r.Week, version + 2, false), "errors.hrm.timesheet.waiting");
        await DatabaseRefusesAsync("ck_timesheet_entries_rules", "update hrm.timesheet_entries set minutes = 1 where timesheet_id = $1", id);

        // The request goes to the line manager; the person cannot decide it, HR reads it, the approver sees what was entered.
        var taskId = await TaskOfAsync(id);
        Assert.Equal(r.ManagerUser, await _h.ScalarAsync<Guid>("select assignee_user_id from wf.workflow_tasks where id = $1", Ct, taskId));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/tasks/{taskId}/approve", new { }, Ct)).Status);
        var seen = await _h.GetAsync(r.ManagerUser, $"{Sheets}/{id}", Ct);
        Assert.Equal(510, seen.Json.GetProperty("sheet").GetProperty("entries").EnumerateArray().Sum(e => e.GetProperty("minutes").GetInt32()));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Approver, $"{Sheets}/{id}", Ct)).Status);
        await DecideAsync(r.ManagerUser, id, "approve");

        // Locked, in the service and in the database.
        Refused(await SaveAsync(r.User, r.Week, version + 4, false), "errors.hrm.timesheet.locked");
        Assert.Equal(r.ManagerUser, await _h.ScalarAsync<Guid>("select approved_by from hrm.timesheets where id = $1 and status = 'approved'", Ct, id));
        await DatabaseRefusesAsync("ck_timesheet_entries_rules", "update hrm.timesheet_entries set minutes = 1 where timesheet_id = $1", id);
        await DatabaseRefusesAsync("ck_timesheet_entries_rules", "delete from hrm.timesheet_entries where timesheet_id = $1", id);
        await DatabaseRefusesAsync("ck_timesheet_entries_rules", """
            insert into hrm.timesheet_entries (id, company_id, timesheet_id, employment_id, work_date, project_id, billable, minutes, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), company_id, id, employment_id, week_start, $2, true, 5, now(), created_by, now(), created_by from hrm.timesheets where id = $1
            """, id, project);
        await DatabaseRefusesAsync("ck_timesheets_rules", "update hrm.timesheets set status = 'draft', approved_at = null, approved_by = null where id = $1", id);
        await DatabaseRefusesAsync("ck_timesheets_rules", "update hrm.timesheets set approved_at = now() where id = $1", id);
        await DatabaseRefusesAsync("ck_timesheets_rules", "delete from hrm.timesheets where id = $1", id);

        // Its hours never leave the reports without the approved correction in their place (R-2790), and no second week holds one of its days (R-2792).
        await DatabaseRefusesAsync("ck_timesheets_replaced", "update hrm.timesheets set status = 'superseded', superseded_at = now() where id = $1", id);
        await DatabaseRefusesAsync("ck_timesheets_rules", """
            insert into hrm.timesheets (id, company_id, employment_id, week_start, week_end, version_no, status, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), company_id, employment_id, week_end, week_end + 6, 1, 'draft', now(), created_by, now(), created_by from hrm.timesheets where id = $1
            """, id);
    }

    [Fact]
    public async Task FR_HRM_ATT_22_R_2791_the_change_log_keeps_what_was_written_in_a_draft_from_everybody_but_its_person()
    {
        const string Note = "TEST-DRAFT-NOTE";
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"));
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var draft = Sheet(await SaveAsync(r.User, r.Week, null, false, E(r.Day(0), project, 60, note: Note), E(r.Day(1), project, 45, note: Note)));
        var id = draft.GetProperty("id").GetGuid();
        var entries = await _h.ScalarAsync<Guid[]>("select array_agg(id) from hrm.timesheet_entries where timesheet_id = $1", Ct, id);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_id = any($1) and changes::text like '%' || $2 || '%'", Ct, entries, Note) > 0); // the log itself is complete
        await SaveAsync(r.User, r.Week, draft.GetProperty("rowVersion").GetInt64(), false, E(r.Day(0), project, 60, note: Note)); // Tuesday is taken out: its row is gone

        async Task HiddenAsync(bool sent)
        {
            foreach (var reader in new[] { auditor, r.ManagerUser, r.Org.Approver })
            {
                foreach (var entry in entries)
                {
                    Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(reader, $"/api/aud/history/hrm.timesheet_entries/{entry}", Ct)).Status);
                }

                Assert.Equal(sent, (await _h.GetAsync(reader, $"/api/aud/history/hrm.timesheets/{id}", Ct)).Status == HttpStatusCode.OK);
            }

            var log = await _h.GetAsync(auditor, $"/api/aud/changes?entityType=hrm.timesheet_entries&entityId={entries[0]}", Ct);
            Assert.True(log.Status == HttpStatusCode.OK, log.Body);
            Assert.Contains(entries[0].ToString(), log.Body, StringComparison.Ordinal); // that something was entered stays visible
            Assert.DoesNotContain(Note, log.Body, StringComparison.Ordinal);
        }

        await HiddenAsync(sent: false);
        var now = Sheet(await _h.GetAsync(r.User, Mine + r.Week, Ct));
        await SendAsync(r.User, r.Week, now.GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 30));
        await HiddenAsync(sent: true);
    }

    [Fact]
    public async Task FR_HRM_ATT_22_a_week_given_back_rejected_or_withdrawn_is_a_draft_again_and_can_be_sent_again()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"));
        async Task<JsonElement> NowAsync() => Sheet(await _h.GetAsync(r.User, Mine + r.Week, Ct));
        var id = await SendAsync(r.User, r.Week, null, E(r.Day(0), project, 60));

        await DecideAsync(r.ManagerUser, id, "return", "Monday is missing");
        var back = await NowAsync();
        Assert.Equal(("draft", "Monday is missing"), (back.GetProperty("status").GetString(), back.GetProperty("returnNote").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"{Sheets}/{id}", Ct)).Status); // the person's own again
        await SendAsync(r.User, r.Week, back.GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 90));

        await DecideAsync(r.ManagerUser, id, "reject", "wrong project");
        back = await NowAsync();
        Assert.Equal(("draft", "wrong project"), (back.GetProperty("status").GetString(), back.GetProperty("returnNote").GetString()));
        await SendAsync(r.User, r.Week, back.GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 30));

        var instance = (await NowAsync()).GetProperty("instanceId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/instances/{instance}/withdraw", new { reason = "one more change" }, Ct)).Status);
        back = await NowAsync();
        Assert.Equal(("draft", JsonValueKind.Null, JsonValueKind.Null), (back.GetProperty("status").GetString(), back.GetProperty("returnNote").ValueKind, back.GetProperty("instanceId").ValueKind));
        await SendAsync(r.User, r.Week, back.GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 45));
        await DecideAsync(r.ManagerUser, id, "approve");
        Assert.Equal((1L, 45), (await _h.ScalarAsync<long>("select count(*) from hrm.timesheets where employment_id = $1", Ct, r.Employment), await _h.ScalarAsync<int>("select minutes from hrm.timesheet_entries where timesheet_id = $1", Ct, id)));
    }

    [Fact]
    public async Task FR_XM_05_FR_HRM_ATT_22_a_correction_is_a_new_version_that_counts_only_once_it_is_approved()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"));
        Task<Answer> CorrectAsync(string? reason) => _h.PostAsync(r.User, $"{Mine}{r.Week}/correction", new { reason }, Ct);
        async Task<long> MinutesAsync(string more = "") => (await ReportAsync(r.ManagerUser, r, "hours", "&by=project" + more)).GetProperty("minutes").GetInt64();

        Refused(await CorrectAsync("nothing to correct"), "errors.hrm.timesheet.not_approved");
        var first = await SendAsync(r.User, r.Week, null, E(r.Day(0), project, 480, note: "kept"));
        await DecideAsync(r.ManagerUser, first, "approve");
        Assert.Equal((480, 480), (await MinutesAsync(), await MinutesAsync("&waiting=true")));

        Refused(await CorrectAsync(" "), "errors.data.required", HttpStatusCode.BadRequest);
        var opened = await CorrectAsync("Two hours were for the other client");
        Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        Assert.Equal(("draft", 2, 480), (Sheet(opened).GetProperty("status").GetString(), Sheet(opened).GetProperty("versionNo").GetInt32(), Sheet(opened).GetProperty("entries")[0].GetProperty("minutes").GetInt32()));
        Assert.Equal(480, opened.Json.GetProperty("before")[0].GetProperty("minutes").GetInt32());
        Refused(await CorrectAsync("again"), "errors.hrm.timesheet.correction_open");

        // Given up: the approved week stays, and the next correction is version 3.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{Mine}{r.Week}/give-up", new { }, Ct)).Status);
        Refused(await _h.PostAsync(r.User, $"{Mine}{r.Week}/give-up", new { }, Ct), "errors.hrm.timesheet.not_correction");
        opened = await CorrectAsync("Two hours were for the other client");
        Assert.Equal(3, Sheet(opened).GetProperty("versionNo").GetInt32());
        var second = await SendAsync(r.User, r.Week, Sheet(opened).GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 360, note: "kept"));
        Refused(await _h.PostAsync(r.User, $"{Mine}{r.Week}/give-up", new { }, Ct), "errors.hrm.timesheet.use_withdraw");

        // It waits: the approved hours count; "with waiting weeks" shows it in place of them, never both.
        Assert.Equal((480, 360), (await MinutesAsync(), await MinutesAsync("&waiting=true")));
        var asked = await _h.GetAsync(r.ManagerUser, $"{Sheets}/{second}", Ct);
        Assert.Equal(("Two hours were for the other client", 480), (Sheet(asked).GetProperty("correctionReason").GetString(), asked.Json.GetProperty("before")[0].GetProperty("minutes").GetInt32()));
        await DecideAsync(r.ManagerUser, second, "approve");
        Assert.Equal((360, 360), (await MinutesAsync(), await MinutesAsync("&waiting=true")));
        Assert.Equal("approved,cancelled,superseded", await _h.ScalarAsync<string>("select string_agg(status, ',' order by status) from hrm.timesheets where employment_id = $1", Ct, r.Employment));
        Assert.Equal(480, await _h.ScalarAsync<int>("select minutes from hrm.timesheet_entries where timesheet_id = $1", Ct, first)); // what was approved first is still there
        await DatabaseRefusesAsync("ck_timesheets_rules", "update hrm.timesheets set superseded_at = now() where id = $1", first);

        // An empty correction says "nothing that week".
        opened = await CorrectAsync("I was on leave");
        var third = await SendAsync(r.User, r.Week, Sheet(opened).GetProperty("rowVersion").GetInt64());
        await DecideAsync(r.ManagerUser, third, "approve");
        Assert.Equal(0, await MinutesAsync());
    }

    [Fact]
    public async Task FR_HRM_ATT_22_R_2794_the_week_of_somebody_who_has_left_is_never_given_back_and_can_still_be_approved()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"));
        var id = await SendAsync(r.User, r.Week, null, E(r.Day(0), project, 480));
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where id = $1", Ct, r.Employment, r.Monday.AddDays(4));
        Refused(await _h.GetAsync(r.User, Mine + r.Week, Ct), "errors.hrm.timesheet.no_employment"); // the person can no longer finish a draft

        var task = await TaskOfAsync(id);
        foreach (var action in new[] { "return", "reject" })
        {
            Refused(await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{task}/{action}", new { comment = "Monday is missing" }, Ct), "errors.hrm.timesheet.person_left", HttpStatusCode.BadRequest);
        }

        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.timesheets where id = $1", Ct, id);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/instances/{instance}/withdraw", new { reason = "one more change" }, Ct)).Status);

        // Nothing moved: it waits with the same request, whoever may read it still does, and the approval counts the hours.
        Assert.Equal(("submitted", task), (await _h.ScalarAsync<string>("select status from hrm.timesheets where id = $1", Ct, id), await TaskOfAsync(id)));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Approver, $"{Sheets}/{id}", Ct)).Status);
        Assert.Equal(0, (await ReportAsync(r.Org.Approver, r, "hours", "&by=project")).GetProperty("minutes").GetInt32());
        await DecideAsync(r.ManagerUser, id, "approve");
        Assert.Equal(480, (await ReportAsync(r.Org.Approver, r, "hours", "&by=project")).GetProperty("minutes").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_ATT_22_R_2799_the_week_without_a_named_employment_is_that_of_the_first_in_its_list()
    {
        var r = await RigAsync();
        var elsewhere = (await RigAsync()).Org.Company; // one employment for each company
        var second = await _h.ScalarAsync<Guid>("""
            insert into hrm.employments
            select (jsonb_populate_record(null::hrm.employments, to_jsonb(e) || jsonb_build_object('id', gen_random_uuid(), 'company_id', $2::uuid, 'employee_no', '0' || e.employee_no, 'is_primary', false))).*
            from hrm.employments e where e.id = $1 returning id
            """, Ct, r.Employment, elsewhere);
        var mine = (await _h.GetAsync(r.User, Mine + r.Week, Ct)).Json;
        Assert.Equal((r.Employment, $"{r.Employment},{second}"), (mine.GetProperty("employmentId").GetGuid(), string.Join(',', mine.GetProperty("employments").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()))));
        Assert.Equal(second, (await _h.GetAsync(r.User, $"{Mine}{r.Week}?employmentId={second}", Ct)).Json.GetProperty("employmentId").GetGuid());
    }

    [Fact]
    public async Task FR_HRM_ATT_22_R_2797_a_correction_changes_the_mark_on_a_closed_project_and_reduces_hours_above_a_newer_limit()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"));
        await DecideAsync(r.ManagerUser, await SendAsync(r.User, r.Week, null, E(r.Day(0), project, 600)), "approve");
        Assert.Equal(HttpStatusCode.OK, (await ChangeProjectAsync(r.Org.Approver, project, p => p["isActive"] = false)).Status);
        await SettingAsync(r, "hrm.att.timesheet_max_day_hours", 8);
        await SettingAsync(r, "hrm.att.timesheet_max_week_hours", 8);
        var opened = Sheet(await _h.PostAsync(r.User, $"{Mine}{r.Week}/correction", new { reason = "An hour less, and the rest is not billable" }, Ct));
        var version = opened.GetProperty("rowVersion").GetInt64();
        Refused(await SaveAsync(r.User, r.Week, version, false, E(r.Day(0), project, 601, billable: false)), "errors.hrm.timesheet.project_closed", HttpStatusCode.BadRequest);
        await DecideAsync(r.ManagerUser, await SendAsync(r.User, r.Week, version, E(r.Day(0), project, 500, billable: false), E(r.Day(0), project, 40)), "approve");
        var report = await ReportAsync(r.ManagerUser, r, "hours", "&by=project");
        Assert.Equal((540, 40), (report.GetProperty("minutes").GetInt32(), report.GetProperty("billableMinutes").GetInt32()));
    }

    [Fact]
    public async Task FR_HRM_ATT_22_R_2798_odd_input_is_refused_and_never_ends_in_an_error_of_the_server()
    {
        var r = await RigAsync();
        Refused(await SaveAsync(r.User, r.Week, null, false, null!, null!), "errors.data.required", HttpStatusCode.BadRequest);
        foreach (var day in new[] { "0001-01-01", "1899-12-31", "2200-01-01", "9999-12-31" })
        {
            Refused(await _h.GetAsync(r.User, Mine + day, Ct), "errors.data.invalid_request", HttpStatusCode.BadRequest);
            Refused(await SaveAsync(r.User, day, null, false), "errors.data.invalid_request", HttpStatusCode.BadRequest);
            Refused(await _h.PostAsync(r.User, $"{Mine}{day}/correction", new { reason = "x" }, Ct), "errors.data.invalid_request", HttpStatusCode.BadRequest);
            Refused(await _h.PostAsync(r.User, $"{Mine}{day}/give-up", new { }, Ct), "errors.data.invalid_request", HttpStatusCode.BadRequest);
            Refused(await _h.GetAsync(r.Org.Approver, $"{Reports}hours?by=project&period=week&from={day}&to={day}", Ct), "errors.hrm.timesheet.range_invalid", HttpStatusCode.BadRequest);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Approver, $"{Sheets}?from={day}&to={day}", Ct)).Status);
        }

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.timesheets where employment_id = $1", Ct, r.Employment));
    }

    // ------------------------------------------------------------------ what may be booked

    [Fact]
    public async Task FR_HRM_ATT_22_only_named_people_book_on_a_project_that_is_not_open_to_all_and_a_closed_project_takes_no_new_hours()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"), openTo: "members");
        var members = $"/api/hrm/timesheet-projects/{project}/members";
        Task<Answer> BookAsync(long? version, int minutes) => SaveAsync(r.User, r.Week, version, false, E(r.Day(0), project, minutes));
        async Task<int> OfferedAsync() => (await _h.GetAsync(r.User, Mine + r.Week, Ct)).Json.GetProperty("projects").GetArrayLength();

        Assert.Equal(0, await OfferedAsync());
        Refused(await BookAsync(null, 60), "errors.hrm.timesheet.project_not_yours", HttpStatusCode.BadRequest);
        var list = await _h.GetAsync(r.Org.Approver, members, Ct);
        var foreign = await RigAsync();
        Refused(await _h.PutAsync(r.Org.Approver, members, new { employmentIds = new[] { foreign.Employment }, rowVersion = list.Json.GetProperty("rowVersion").GetInt64() }, Ct), "errors.hrm.timesheet.member_unknown", HttpStatusCode.BadRequest);
        var set = await _h.PutAsync(r.Org.Approver, members, new { employmentIds = new[] { r.Employment, r.Manager }, rowVersion = list.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        Assert.Equal(2, set.Json.GetProperty("people").GetArrayLength());
        Refused(await _h.PutAsync(r.Org.Approver, members, new { employmentIds = Array.Empty<Guid>(), rowVersion = list.Json.GetProperty("rowVersion").GetInt64() }, Ct), Stale);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(r.ManagerUser, members, new { employmentIds = Array.Empty<Guid>(), rowVersion = 1 }, Ct)).Status);

        Assert.Equal(1, await OfferedAsync());
        var saved = await BookAsync(null, 60);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var version = Sheet(saved).GetProperty("rowVersion").GetInt64();

        // Closed: the hours that stand may stay or shrink, not grow; and the reports keep them.
        Assert.Equal(HttpStatusCode.OK, (await ChangeProjectAsync(r.Org.Approver, project, p => p["isActive"] = false)).Status);
        Refused(await BookAsync(version, 61), "errors.hrm.timesheet.project_closed", HttpStatusCode.BadRequest);
        var less = await BookAsync(version, 45);
        Assert.True(less.Status == HttpStatusCode.OK, less.Body);
        Assert.False(Assert.Single(less.Json.GetProperty("projects").EnumerateArray()).GetProperty("bookable").GetBoolean());
        await DecideAsync(r.ManagerUser, await SendAsync(r.User, r.Week, Sheet(less).GetProperty("rowVersion").GetInt64(), E(r.Day(0), project, 45)), "approve");
        Assert.Equal(45, (await ReportAsync(r.ManagerUser, r, "hours", "&by=person")).GetProperty("minutes").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_ATT_22_limits_days_and_tasks_are_checked_by_the_server_and_a_week_after_a_change_of_the_first_day_is_shorter()
    {
        var r = await RigAsync();
        var project = await ProjectAsync(r, Code("P"), first: r.Monday.AddDays(1));
        var other = await ProjectAsync(r, Code("P"));
        var task = await TaskAsync(r, other, Code("T"));
        await SettingAsync(r, "hrm.att.timesheet_max_day_hours", 8);
        await SettingAsync(r, "hrm.att.timesheet_max_week_hours", 10);
        Refused(await SaveAsync(r.User, r.Week, null, false, E(r.Day(0), project, 60)), "errors.hrm.timesheet.project_day", HttpStatusCode.BadRequest);
        Refused(await SaveAsync(r.User, r.Week, null, false, E(r.Day(1), project, 60, task: task)), "errors.hrm.timesheet.task_unknown", HttpStatusCode.BadRequest);
        Refused(await SaveAsync(r.User, r.Week, null, false, E(r.Day(1), project, 300), E(r.Day(1), other, 181)), "errors.hrm.timesheet.day_limit", HttpStatusCode.BadRequest);
        Refused(await SaveAsync(r.User, r.Week, null, false, E(r.Day(1), project, 480), E(r.Day(2), other, 121)), "errors.hrm.timesheet.week_limit", HttpStatusCode.BadRequest);
        Refused(await SaveAsync(r.User, r.Week, null, true), "errors.hrm.timesheet.empty", HttpStatusCode.BadRequest);
        var today = r.Org.Today;
        Refused(await SaveAsync(r.User, ReportOrg.Iso(today), null, true, E(ReportOrg.Iso(today), other, 60), E(ReportOrg.Iso(NextDay(today)), other, 60)),
            today.DayOfWeek == DayOfWeek.Sunday ? "errors.hrm.timesheet.day_outside" : "errors.hrm.timesheet.not_yet", HttpStatusCode.BadRequest);
        Refused(await SaveAsync(r.User, ReportOrg.Iso(today.AddDays(-200)), null, false, E(ReportOrg.Iso(today.AddDays(-200)), other, 60)), "errors.hrm.timesheet.day_closed", HttpStatusCode.BadRequest);

        // Another person's employment is never taken, not even by HR with a scope for everybody.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(r.ManagerUser, Mine + r.Week, new { employmentId = r.Employment, entries = Array.Empty<object>() }, Ct)).Status);
        Refused(await SaveAsync(r.Org.Hr, r.Week, null, false, E(r.Day(1), project, 60)), "errors.hrm.timesheet.no_employment");

        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.User, r.Week, null, false, E(r.Day(6), other, 60))).Status);
        await SettingAsync(r, "loc.week.first_day", "sunday");
        var stored = await _h.GetAsync(r.User, Mine + r.Day(6), Ct);
        var next = await _h.GetAsync(r.User, Mine + r.Day(7), Ct);
        Assert.Equal((r.Day(0), r.Day(6), r.Day(7), r.Day(12)), (stored.Json.GetProperty("weekStart").GetString(), stored.Json.GetProperty("weekEnd").GetString(), next.Json.GetProperty("weekStart").GetString(), next.Json.GetProperty("weekEnd").GetString()));
        Assert.Equal(6, next.Json.GetProperty("days").GetArrayLength());

        static DateOnly NextDay(DateOnly d) => d.AddDays(1);
    }

    [Fact]
    public async Task FR_HRM_ATT_22_FR_XM_05_a_project_keeps_its_client_once_hours_are_booked_and_nothing_of_the_lists_is_deleted()
    {
        var r = await RigAsync();
        var (a, b) = (await ClientAsync(r, Code("C")), await ClientAsync(r, Code("C")));
        var project = await ProjectAsync(r, Code("P"), a);
        var task = await TaskAsync(r, project, Code("T"));
        Assert.Equal(HttpStatusCode.OK, (await ChangeProjectAsync(r.Org.Approver, project, p => p["clientId"] = b)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(r.User, r.Week, null, false, E(r.Day(0), project, 60, task: task))).Status);
        var refused = await ChangeProjectAsync(r.Org.Approver, project, p => p["clientId"] = a);
        Assert.Equal((HttpStatusCode.BadRequest, true), (refused.Status, refused.Body.Contains("ck_timesheet_lists_rules", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.OK, (await ChangeProjectAsync(r.Org.Approver, project, p => p["lastDay"] = r.Day(3))).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _h.DeleteAsync(r.Org.Approver, $"/api/hrm/timesheet-projects/{project}", Ct)).Status);
        await DatabaseRefusesAsync("ck_timesheet_lists_rules", "delete from hrm.timesheet_project_tasks where id = $1", task);
        await DatabaseRefusesAsync("ck_timesheet_lists_rules", "update hrm.timesheet_project_tasks set project_id = $2 where id = $1", task, await ProjectAsync(r, Code("P")));
    }

    // ------------------------------------------------------------------ who sees what

    [Fact]
    public async Task FR_HRM_ATT_22_reports_add_up_to_their_entries_stay_in_the_data_scope_and_the_file_equals_the_screen()
    {
        var r = await RigAsync();
        var (otherManager, otherManagerUser) = await r.Org.HireAsync("line_manager");
        var (outsider, outsiderUser) = await r.Org.HireAsync(manager: otherManager);
        var client = await ClientAsync(r, "CLIENT-A");
        var (external, own) = (await ProjectAsync(r, "EXT", client), await ProjectAsync(r, "OWN"));
        await DecideAsync(r.ManagerUser, await SendAsync(r.User, r.Week, null, E(r.Day(0), external, 300, note: "=1+1"), E(r.Day(1), external, 100, billable: false), E(r.Day(2), own, 200, billable: false)), "approve");
        await DecideAsync(otherManagerUser, await SendAsync(outsiderUser, r.Week, null, E(r.Day(0), external, 60)), "approve");

        var all = await ReportAsync(r.Org.Approver, r, "hours", "&by=project");
        Assert.Equal([("EXT", 460, 360, 0.7826m), ("OWN", 200, 0, 0m)], all.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("minutes").GetInt32(), i.GetProperty("billableMinutes").GetInt32(), i.GetProperty("billableShare").GetDecimal())));
        Assert.Equal((660, 360), (all.GetProperty("minutes").GetInt32(), all.GetProperty("billableMinutes").GetInt32()));
        var clients = (await ReportAsync(r.Org.Approver, r, "hours", "&by=client&period=month")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(("CLIENT-A", JsonValueKind.Null), (clients[0].GetProperty("code").GetString(), clients[^1].GetProperty("id").ValueKind)); // the company's own work comes last, without a client
        Assert.Equal(200, (await ReportAsync(r.Org.Approver, r, "hours", "&by=person&noClient=true")).GetProperty("minutes").GetInt32());
        var weekly = await ReportAsync(r.Org.Approver, r, "hours", $"&by=person&clientId={client}&period=week");
        Assert.Equal(460, weekly.GetProperty("minutes").GetInt32());
        Assert.All(weekly.GetProperty("items").EnumerateArray(), i => Assert.Equal((r.Day(0), r.Day(6)), (i.GetProperty("period").GetString(), i.GetProperty("periodEnd").GetString()))); // the screen opens the entries of exactly these days

        // The manager: the team only, in the report, the entries, the list and by id.
        var team = await ReportAsync(r.ManagerUser, r, "hours", "&by=person");
        Assert.Equal((1, 600), (team.GetProperty("total").GetInt32(), team.GetProperty("minutes").GetInt32()));
        var lines = await ReportAsync(r.ManagerUser, r, "entries", string.Empty);
        Assert.Equal(600, lines.GetProperty("items").EnumerateArray().Sum(i => i.GetProperty("minutes").GetInt32()));
        Assert.Equal(1, (await _h.GetAsync(r.ManagerUser, $"{Sheets}?companyId={r.Org.Company}", Ct)).Json.GetProperty("total").GetInt32());
        var foreign = await _h.ScalarAsync<Guid>("select id from hrm.timesheets where employment_id = $1", Ct, outsider);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.ManagerUser, $"{Sheets}/{foreign}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.User, $"{Reports}hours?by=project&from={r.Day(0)}&to={r.Day(6)}", Ct)).Status);
        Assert.Equal(1, (await _h.GetAsync(r.User, Sheets, Ct)).Json.GetProperty("total").GetInt32()); // the person's own weeks
        Refused(await _h.GetAsync(r.ManagerUser, $"{Reports}hours?by=project&from={r.Day(0)}", Ct), "errors.hrm.timesheet.range_invalid", HttpStatusCode.BadRequest);
        Refused(await _h.GetAsync(r.ManagerUser, $"{Reports}hours?by=colour&from={r.Day(0)}&to={r.Day(1)}", Ct), "errors.hrm.timesheet.group_unknown", HttpStatusCode.BadRequest);

        // The file is made as the person who asked: the team's entries, a formula in a note stays text.
        await _h.AssignAsync(r.ManagerUser, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var query = new { companyId = r.Org.Company, from = r.Day(0), to = r.Day(6), by = "project" };
        var hours = await ExportAsync(r, "hours", query, ["code", "minutes", "hours", "billableShare"]);
        Assert.Contains("EXT,400,6.67,0.75", hours, StringComparison.Ordinal);
        Assert.Contains("OWN,200,3.33,0", hours, StringComparison.Ordinal);
        var entries = await ExportAsync(r, "entries", query, ["date", "clientCode", "projectCode", "billable", "minutes", "note"]);
        Assert.Equal(3, entries.Split('\n').Count(l => l.StartsWith("20", StringComparison.Ordinal)));
        Assert.DoesNotContain(",=1+1", entries, StringComparison.Ordinal);
    }

    private async Task<string> ExportAsync(Rig r, string code, object query, string[] columns)
    {
        const string exports = "/api/itg/exports";
        var asked = await _h.PostAsync(r.ManagerUser, exports, new { source = "hrm.rpt_att_timesheet_" + code, query, format = "csv", companyId = r.Org.Company, language = "en", reason = "Invoice", columns = columns.Select(c => new { field = c, label = c }) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(r.ManagerUser, $"{exports}/{id}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.ManagerUser));
        using var file = await client.GetAsync(new Uri($"{exports}/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task FR_HRM_ATT_22_the_worked_hours_of_the_day_stand_beside_the_entry_for_whoever_may_read_them()
    {
        ReportOrg.AvoidMidnight(_h);
        var r = await RigAsync();
        var from = r.Org.Today.AddDays(-60);
        var (policy, _) = await _h.ActivePolicyAsync(r.Org.Hr, r.Org.Company, "attendance", ReportOrg.PolicyParameters, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Org.Hr, r.Org.Company, "attendance", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]))).Status);
        var day = r.Monday.AddDays(1);
        await r.Org.RosterAsync(r.Employment, await r.Org.ShiftAsync("09:00", "17:00"), day);
        await r.Org.PunchAsync(r.Employment, (ReportOrg.At(day, "09:00"), "in"), (ReportOrg.At(day, "17:00"), "out"));
        await r.Org.ProcessAsync(r.Employment, day, day);
        var worked = await _h.ScalarAsync<int>("select worked_minutes from hrm.attendance_days where employment_id = $1 and work_date = $2 and superseded_at is null", Ct, r.Employment, day);
        Assert.True(worked > 0);

        static JsonElement Day(Answer a, int n) => a.Json.GetProperty("days")[n].GetProperty("attendanceMinutes");
        var own = await _h.GetAsync(r.User, Mine + r.Week, Ct);
        Assert.Equal((worked, JsonValueKind.Null), (Day(own, 1).GetInt32(), Day(own, 0).ValueKind));
        var project = await ProjectAsync(r, Code("P"));
        var id = await SendAsync(r.User, r.Week, null, E(r.Day(1), project, worked + 60)); // more than attendance says is not refused: it is information
        Assert.Equal(worked, Day(await _h.GetAsync(r.ManagerUser, $"{Sheets}/{id}", Ct), 1).GetInt32());

        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.timesheets.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var without = await _h.GetAsync(reader, $"{Sheets}/{id}", Ct);
        Assert.Equal((false, JsonValueKind.Null), (without.Json.GetProperty("attendanceShown").GetBoolean(), Day(without, 1).ValueKind));
    }
}
