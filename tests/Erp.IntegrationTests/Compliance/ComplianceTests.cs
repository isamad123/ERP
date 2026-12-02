using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Compliance;

/// <summary>
/// The compliance calendar (slice S1.46a; FR-HRM-CPL-01) through the real API, the real job worker (the daily job) and a real PostgreSQL: obligations make tasks per period, reminders go once per stage,
/// filing needs a clean proof file (and the database refuses a filed task without one), overdue tasks are told to HR, and a retired obligation closes its untouched future tasks. Company dates come from the
/// harness clock in Asia/Karachi; no statutory value is used (the recurrence and numbers are the test's own).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ComplianceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = "/api/hrm/compliance";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Code() => "CPL" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private static object Body(Guid company, string code, object? recurrence = null, int[]? leads = null, Guid? role = null, string? authority = "Test authority", string? template = null, long? rowVersion = null) => new
    {
        companyId = company, code, name = new { en = "Obligation " + code, ur = "ذمہ داری " + code }, authority, recurrence = recurrence ?? new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 },
        leadDays = leads, ownerRoleId = role, templateCode = template, rowVersion,
    };

    private async Task<JsonElement> CreateAsync(Guid user, object body)
    {
        var made = await _h.PostAsync(user, Root + "/obligations", body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private async Task<List<JsonElement>> TasksAsync(Guid user, Guid obligation, string query = "")
    {
        var got = await _h.GetAsync(user, $"{Root}/tasks?obligationId={obligation}{query}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return [.. got.Json.GetProperty("items").EnumerateArray().Select(t => t.Clone())];
    }

    private async Task<Guid> ProofAsync(Guid company, Guid task, string status = "clean")
    {
        var file = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.compliance_tasks', $3, 'proof.pdf', 'application/pdf', 100, 'x', 'test/' || $1::text, 1, true, $4, now(), $5, now(), $5, 1)
            """, Ct, file, company, task, status, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        return file;
    }

    private Task<long> OutboxAsync(string type, Guid aggregate) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, aggregate);

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_an_obligation_makes_a_task_for_each_period_whose_due_date_is_in_the_window_and_refuses_bad_input()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var created = await CreateAsync(o.Hr, Body(o.Company, Code(), leads: [7]));
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("tenant", created.GetProperty("source").GetString());
        Assert.Equal([7], created.GetProperty("leadDays").EnumerateArray().Select(e => e.GetInt32()));

        var tasks = await TasksAsync(o.Hr, id);
        var today = o.Today;
        var expected = Enumerable.Range(0, 91).Select(i => today.AddDays(i)).Where(d => d.Day == 15).ToList(); // the 15th of the month after each period, from today to today + 90 days
        Assert.Equal(expected, tasks.Select(t => DateOnly.Parse(t.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(expected.Select(d => d.AddMonths(-1).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)), tasks.Select(t => t.GetProperty("periodLabel").GetString()));
        Assert.All(tasks, t => Assert.Equal(created.GetProperty("authority").GetString(), t.GetProperty("authority").GetString()));
        Assert.Equal(tasks.Count, (await _h.GetAsync(o.Hr, $"{Root}/obligations/{id}", Ct)).Json.GetProperty("openTasks").GetInt32());

        // Generating again changes nothing; a second code, a bad recurrence and bad lead days are refused with the field.
        Assert.Equal(0, (await _h.PostAsync(o.Hr, $"{Root}/obligations/{id}/generate", null, Ct)).Json.GetProperty("made").GetInt32());
        async Task<string[]> RefusedAsync(object body, string field)
        {
            var refused = await _h.PostAsync(o.Hr, Root + "/obligations", body, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            return [.. refused.Json.GetProperty("errors").GetProperty(field).EnumerateArray().Select(e => e.GetString()!)];
        }

        Assert.Equal(["errors.hrm.compliance.code_taken"], await RefusedAsync(Body(o.Company, created.GetProperty("code").GetString()!.ToLowerInvariant()), "code"));
        Assert.Equal(["errors.hrm.compliance.recurrence_invalid"], await RefusedAsync(Body(o.Company, Code(), new { frequency = "weekly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 }), "recurrence"));
        Assert.Equal(["errors.hrm.compliance.lead_days_invalid"], await RefusedAsync(Body(o.Company, Code(), leads: [0]), "leadDays"));
        Assert.Equal(["errors.hrm.compliance.authority_required"], await RefusedAsync(Body(o.Company, Code(), authority: ""), "authority"));
        Assert.Equal(["errors.hrm.compliance.template_unknown"], await RefusedAsync(Body(o.Company, Code(), template: "nothing"), "templateCode"));
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_the_window_follows_the_company_setting_for_days_ahead()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/hrm.cpl.ahead_days", new { layer = "company", scopeId = o.Company, value = 20, reason = "test" }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        var recurrence = new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 };
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code(), recurrence))).GetProperty("id").GetGuid();
        Assert.All(await TasksAsync(o.Hr, id), t => Assert.True(DateOnly.Parse(t.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture) <= o.Today.AddDays(20)));
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_completion_needs_a_clean_proof_file_of_the_task_and_the_database_refuses_a_filed_task_without_one()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code()))).GetProperty("id").GetGuid();
        var tasks = await TasksAsync(o.Hr, id);
        var (a, b) = (tasks[0], tasks[1]);
        var taskId = a.GetProperty("id").GetGuid();
        var version = a.GetProperty("rowVersion").GetInt64();

        // No file, a file that is not the task's, a file that is not clean: refused with its key; the task stays open.
        var none = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.Equal("errors.hrm.compliance.proof_required", none.Json.GetProperty("errors").GetProperty("fileId")[0].GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { fileId = Guid.NewGuid(), rowVersion = version }, Ct)).Status);
        var infected = await ProofAsync(o.Company, taskId, "infected");
        var refused = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { fileId = infected, rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("open", (await _h.ScalarAsync<string>("select case when status in ('upcoming','due','overdue') then 'open' else status end from hrm.compliance_tasks where id = $1", Ct, taskId)));
        var future = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { fileId = await ProofAsync(o.Company, taskId), filedOn = ReportOrg.Iso(o.Today.AddDays(1)), rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, future.Status);

        // A clean file of the task files it; the task keeps who, when and the file; filing twice is refused.
        var proof = await ProofAsync(o.Company, taskId);
        var filed = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { fileId = proof, note = "Ref 42", rowVersion = version }, Ct);
        Assert.True(filed.Status == HttpStatusCode.OK, filed.Body);
        Assert.Equal("filed", filed.Json.GetProperty("status").GetString());
        Assert.Equal(proof, filed.Json.GetProperty("evidenceFileId").GetGuid());
        Assert.Equal(ReportOrg.Iso(o.Today), filed.Json.GetProperty("filedOn").GetString());
        Assert.Equal(o.Hr, await _h.ScalarAsync<Guid>("select closed_by from hrm.compliance_tasks where id = $1", Ct, taskId));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/file", new { fileId = proof, rowVersion = filed.Json.GetProperty("rowVersion").GetInt64() }, Ct)).Status);

        // The database itself refuses a filed task without proof, and a task not applicable without a reason (invariant: completion needs a proof file).
        var other = b.GetProperty("id").GetGuid();
        var e1 = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.compliance_tasks set status = 'filed', filed_on = current_date where id = $1", Ct, other));
        Assert.Equal("ck_compliance_tasks_filed_proof", e1.ConstraintName);
        var e2 = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.compliance_tasks set status = 'not_applicable' where id = $1", Ct, other));
        Assert.Equal("ck_compliance_tasks_not_applicable_reason", e2.ConstraintName);
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_a_task_that_does_not_apply_needs_a_reason_and_is_then_left_alone_by_the_reminders()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code(), leads: [400 / 10]))).GetProperty("id").GetGuid();
        var task = (await TasksAsync(o.Hr, id))[0];
        var taskId = task.GetProperty("id").GetGuid();
        var version = task.GetProperty("rowVersion").GetInt64();
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/not-applicable", new { reason = " ", rowVersion = version }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/not-applicable", new { reason = "x", rowVersion = (long?)null }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/not-applicable", new { reason = "x", rowVersion = version + 5 }, Ct)).Status);
        var done = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/not-applicable", new { reason = "No staff in this province", rowVersion = version }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("not_applicable", done.Json.GetProperty("status").GetString());
        Assert.Equal("No staff in this province", done.Json.GetProperty("note").GetString());

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        _h.Clock.Advance(TimeSpan.FromDays(60));
        await rig.QueueAsync("hrm.compliance_daily", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0, await OutboxAsync("hrm.compliance.due", taskId));
        Assert.Equal(0, await OutboxAsync("hrm.compliance.overdue", taskId));
        Assert.Equal("not_applicable", await _h.ScalarAsync<string>("select status from hrm.compliance_tasks where id = $1", Ct, taskId));
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_reminders_go_at_the_lead_day_and_on_the_due_date_once_each_overdue_goes_to_HR_once_and_status_follows_the_date()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var role = await _h.RoleAsync(Ct, ["hrm.compliance_tasks.read", "hrm.compliance_tasks.update", "hrm.compliance_obligations.read"]);
        var holder = await _h.UserAsync(Ct);
        await _h.AssignAsync(holder, role, o.Company, _h.Today.AddDays(-1), null, Ct);
        var roleCode = await _h.ScalarAsync<string>("select code from iam.roles where id = $1", Ct, role);

        // A task due ten days from today: the obligation is due on that day of the month after the period.
        var target = o.Today.AddDays(10);
        var pickDay = target.Day <= 28 ? target : target.AddDays(-(target.Day - 28)); // keep the day inside every month; the task chosen below is the one on `due`
        var due = pickDay;
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code(), new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = due.Day }, leads: [7], role: role))).GetProperty("id").GetGuid();
        var task = (await TasksAsync(o.Hr, id)).First(t => DateOnly.Parse(t.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture) >= o.Today);
        var taskId = task.GetProperty("id").GetGuid();
        var dueDate = DateOnly.Parse(task.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(dueDate.DayNumber - o.Today.DayNumber, task.GetProperty("daysToDue").GetInt32());

        // The role's holder sees it among "mine"; somebody without the role does not.
        Assert.Contains(taskId, (await _h.GetAsync(holder, $"{Root}/tasks?mine=true&obligationId={id}", Ct)).Json.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(stranger, $"{Root}/tasks?mine=true", Ct)).Status);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        async Task RunAsync()
        {
            await rig.QueueAsync("hrm.compliance_daily", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        async Task<string> StatusAsync() => await _h.ScalarAsync<string>("select status from hrm.compliance_tasks where id = $1", Ct, taskId);

        var lead = dueDate.DayNumber - o.Today.DayNumber - 7; // days until the lead day (7 days before the due date)
        if (lead > 0)
        {
            await RunAsync();
            Assert.Equal(0, await OutboxAsync("hrm.compliance.due", taskId));
            Assert.Equal("upcoming", await StatusAsync());
            _h.Clock.Advance(TimeSpan.FromDays(lead));
        }

        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.compliance.due", taskId)); // the lead day
        Assert.Equal("due", await StatusAsync());
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.compliance.due", taskId)); // each stage once
        Assert.Equal(roleCode.ToLowerInvariant(), await _h.ScalarAsync<string>("select payload->'role_codes'->>0 from hrm.outbox_messages where event_type = 'hrm.compliance.due' and aggregate_id = $1", Ct, taskId));
        _h.Clock.Advance(TimeSpan.FromDays(7));
        await RunAsync();
        Assert.Equal(2, await OutboxAsync("hrm.compliance.due", taskId)); // the due date itself
        Assert.Equal("due", await StatusAsync());
        Assert.Equal(0, await OutboxAsync("hrm.compliance.overdue", taskId));
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.compliance.overdue", taskId));
        Assert.Equal("overdue", await StatusAsync());
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.compliance.overdue", taskId));
        Assert.Equal(2, await OutboxAsync("hrm.compliance.due", taskId));

        // The overdue task is on the queue of the summary and the list; once filed, nothing more is sent.
        var summary = (await _h.GetAsync(o.Hr, $"{Root}/summary?companyId={o.Company}", Ct)).Json;
        Assert.True(summary.GetProperty("overdue").GetInt32() >= 1);
        Assert.Contains(taskId, (await _h.GetAsync(o.Hr, $"{Root}/tasks?status=overdue&obligationId={id}", Ct)).Json.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        var fresh = (await TasksAsync(o.Hr, id)).Single(t => t.GetProperty("id").GetGuid() == taskId);
        var filed = await _h.PostAsync(holder, $"{Root}/tasks/{taskId}/file", new { fileId = await ProofAsync(o.Company, taskId), rowVersion = fresh.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(filed.Status == HttpStatusCode.OK, filed.Body);
        _h.Clock.Advance(TimeSpan.FromDays(5));
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.compliance.overdue", taskId));
        Assert.Equal("filed", await StatusAsync());
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_a_task_is_given_only_to_a_holder_of_the_owner_role_and_the_reminder_names_that_person()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var role = await _h.RoleAsync(Ct, ["hrm.compliance_tasks.read", "hrm.compliance_tasks.update"]);
        var holder = await _h.UserAsync(Ct);
        await _h.AssignAsync(holder, role, o.Company, _h.Today.AddDays(-1), null, Ct);
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code(), leads: [200 / 10], role: role))).GetProperty("id").GetGuid();
        var task = (await TasksAsync(o.Hr, id))[0];
        var taskId = task.GetProperty("id").GetGuid();
        var stranger = await _h.UserAsync(Ct);
        var refused = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/assign", new { ownerUserId = stranger, rowVersion = task.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        var given = await _h.PostAsync(o.Hr, $"{Root}/tasks/{taskId}/assign", new { ownerUserId = holder, rowVersion = task.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(given.Status == HttpStatusCode.OK, given.Body);
        Assert.Equal(holder, given.Json.GetProperty("ownerUserId").GetGuid());

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dueDate = DateOnly.Parse(task.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        _h.Clock.Advance(TimeSpan.FromDays(Math.Max(0, dueDate.DayNumber - o.Today.DayNumber)));
        await rig.QueueAsync("hrm.compliance_daily", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal(holder.ToString(), await _h.ScalarAsync<string>("select payload->>'owner_user_id' from hrm.outbox_messages where event_type = 'hrm.compliance.due' and aggregate_id = $1 limit 1", Ct, taskId));
        Assert.Equal(0, await _h.ScalarAsync<int>("select jsonb_array_length(payload->'role_codes') from hrm.outbox_messages where event_type = 'hrm.compliance.due' and aggregate_id = $1 limit 1", Ct, taskId));
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_retiring_an_obligation_closes_its_untouched_future_tasks_and_keeps_filed_ones()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code()))).GetProperty("id").GetGuid();
        var tasks = await TasksAsync(o.Hr, id);
        var filedId = tasks[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"{Root}/tasks/{filedId}/file", new { fileId = await ProofAsync(o.Company, filedId), rowVersion = tasks[0].GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var retired = await _h.DeleteAsync(o.Hr, $"{Root}/obligations/{id}", Ct);
        Assert.True(retired.Status == HttpStatusCode.OK, retired.Body);
        Assert.False(retired.Json.GetProperty("isActive").GetBoolean());
        var after = await TasksAsync(o.Hr, id);
        Assert.Equal("filed", after.Single(t => t.GetProperty("id").GetGuid() == filedId).GetProperty("status").GetString());
        Assert.All(after.Where(t => t.GetProperty("id").GetGuid() != filedId), t => Assert.Equal("not_applicable", t.GetProperty("status").GetString()));
        Assert.Equal(0, (await _h.PostAsync(o.Hr, $"{Root}/obligations/{id}/generate", null, Ct)).Json.GetProperty("made").GetInt32());
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_permissions_are_checked_on_every_action_and_an_employee_has_no_calendar()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var id = (await CreateAsync(o.Hr, Body(o.Company, Code()))).GetProperty("id").GetGuid();
        var task = (await TasksAsync(o.Hr, id))[0];
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, Root + "/obligations", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, Root + "/tasks", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, Root + "/summary", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Root + "/obligations", Body(o.Company, Code()), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, $"{Root}/tasks/{task.GetProperty("id").GetGuid()}/not-applicable", new { reason = "x", rowVersion = 1 }, Ct)).Status);

        // A payroll officer reads the calendar but cannot change it or file.
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(officer, Root + "/obligations", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(officer, Root + "/obligations", Body(o.Company, Code()), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(officer, $"{Root}/tasks/{task.GetProperty("id").GetGuid()}/not-applicable", new { reason = "x", rowVersion = 1 }, Ct)).Status);
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager, $"{Root}/tasks/{task.GetProperty("id").GetGuid()}/not-applicable", new { reason = "Not for us", rowVersion = task.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_01_the_change_of_an_obligation_keeps_its_tasks_and_a_stale_row_version_is_refused()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var made = await CreateAsync(o.Hr, Body(o.Company, Code(), leads: [3]));
        var id = made.GetProperty("id").GetGuid();
        var before = (await TasksAsync(o.Hr, id)).Select(t => t.GetProperty("id").GetGuid()).ToList();
        var changed = await _h.PutAsync(o.Hr, $"{Root}/obligations/{id}", Body(o.Company, null!, leads: [5, 1], authority: "Other authority", rowVersion: made.GetProperty("rowVersion").GetInt64()), Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal("Other authority", changed.Json.GetProperty("authority").GetString());
        Assert.Equal([5, 1], changed.Json.GetProperty("leadDays").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(before, (await TasksAsync(o.Hr, id)).Select(t => t.GetProperty("id").GetGuid()));
        var stale = await _h.PutAsync(o.Hr, $"{Root}/obligations/{id}", Body(o.Company, null!, rowVersion: made.GetProperty("rowVersion").GetInt64()), Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
    }

    // ------------------------------------------------------------------ S1.54b gap G5 (CR-126): a weekly recurrence

    [Fact]
    public async Task S154b_FR_HRM_CPL_01_G5_a_weekly_obligation_makes_one_task_per_week_and_an_admins_change_of_the_week_is_used_by_the_next_generation()
    {
        // TEST recurrence: weeks ending on Sunday (7), due 7 days later (the customer's values; a pack may carry the same as data).
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var made = await CreateAsync(o.Hr, Body(o.Company, Code(), new { frequency = "weekly", weekEndsOn = 7, dueDaysAfter = 7 }, leads: [2]));
        var id = made.GetProperty("id").GetGuid();
        Assert.Equal("weekly", made.GetProperty("recurrence").GetProperty("frequency").GetString());
        Assert.Equal(7, made.GetProperty("recurrence").GetProperty("weekEndsOn").GetInt32());
        var tasks = await TasksAsync(o.Hr, id);
        static DateOnly D(JsonElement t, string name) => DateOnly.Parse(t.GetProperty(name).GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var expected = Enumerable.Range(0, 91).Select(i => o.Today.AddDays(i)).Where(d => d.DayOfWeek == DayOfWeek.Sunday).ToList(); // due dates from today to today + 90
        Assert.Equal(expected, tasks.Select(t => D(t, "dueDate")));
        Assert.All(tasks, t => Assert.Equal(DayOfWeek.Sunday, D(t, "periodEnd").DayOfWeek));
        Assert.All(tasks, t => Assert.Equal(D(t, "periodEnd").AddDays(7), D(t, "dueDate")));
        Assert.All(tasks, t => Assert.Equal("W" + t.GetProperty("periodEnd").GetString(), t.GetProperty("periodLabel").GetString()));

        // An HR administrator changes the week to end on Friday with 3 days to file: the tasks made already stay, the next generation follows the new recurrence.
        var changed = await _h.PutAsync(o.Hr, $"{Root}/obligations/{id}", Body(o.Company, null!, new { frequency = "weekly", weekEndsOn = 5, dueDaysAfter = 3 }, leads: [2], rowVersion: made.GetProperty("rowVersion").GetInt64()), Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal(5, changed.Json.GetProperty("recurrence").GetProperty("weekEndsOn").GetInt32());
        var after = await TasksAsync(o.Hr, id);
        var fridays = after.Where(t => D(t, "periodEnd").DayOfWeek == DayOfWeek.Friday).ToList();
        Assert.NotEmpty(fridays);
        Assert.All(fridays, t => Assert.Equal(D(t, "periodEnd").AddDays(3), D(t, "dueDate")));
        Assert.Equal(tasks.Count, after.Count(t => D(t, "periodEnd").DayOfWeek == DayOfWeek.Sunday));

        // A weekly recurrence with a monthly field, or a day outside 1 to 7, is refused with the field.
        foreach (var bad in new object[] { new { frequency = "weekly", weekEndsOn = 8, dueDaysAfter = 7 }, new { frequency = "weekly", weekEndsOn = 7, dueDaysAfter = 7, dueDay = 15 } })
        {
            var refused = await _h.PostAsync(o.Hr, Root + "/obligations", Body(o.Company, Code(), bad), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Contains("errors.hrm.compliance.recurrence_invalid", refused.Body, StringComparison.Ordinal);
        }
    }
}
