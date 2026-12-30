using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Npgsql;

namespace Erp.IntegrationTests.Separations;

/// <summary>
/// Separations, the clearance contract, the last-working-day job and the probation outcome (slice S1.25b; FR-HRM-ONB-03, -04, -06, -12, -13, -14, FR-HRM-EMP-17, FR-XM-05, FR-XM-29, FR-XM-32) through the
/// real API, the real approval engine, the real job worker and a real PostgreSQL. Company dates come from the harness clock in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SeparationTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Separations = "/api/hrm/separations";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] Permanent = ["permanent"];
    private static readonly object[] NoObjects = [];
    private const string ClosedNotices = "select count(*) from hrm.outbox_messages where event_type = 'hrm.separation.closed' and aggregate_id = $1";

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Code() => "T" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>A notice policy of <paramref name="days"/> days for permanent employees from long ago (the test's own number).</summary>
    private async Task NoticeAsync(ReportOrg o, int days)
    {
        var from = o.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(o.Hr, o.Company, "notice_period", new { bands = new[] { new { serviceMonthsFrom = 0, days } } }, from, Ct);
        var set = await _h.ActivateSetAsync(o.Hr, o.Company, "notice_period", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private async Task<Guid> HrRoleAsync() => await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct);

    /// <summary>An offboarding template for everyone: two clearance items (HR's queue and the employee) and a plain one, due on the last working day.</summary>
    private async Task OffboardingAsync(ReportOrg o)
    {
        var hr = await HrRoleAsync();
        var made = await _h.PostAsync(o.Hr, "/api/hrm/checklist-setup/templates", new
        {
            companyId = o.Company, code = Code(), kind = "offboarding", name = new { en = "Offboarding", ur = "آف بورڈنگ" }, appliesRule = new { conditions = NoObjects }, seq = 1,
            items = new object[]
            {
                new { title = new { en = "Return the laptop", ur = "لیپ ٹاپ واپس کریں" }, ownerKind = "hr", ownerRoleId = hr, dueOffsetDays = 0, isClearance = true },
                new { title = new { en = "Hand over the files" }, ownerKind = "employee", dueOffsetDays = -1, isClearance = true },
                new { title = new { en = "Exit interview note" }, ownerKind = "hr", ownerRoleId = hr, dueOffsetDays = 0, isClearance = false },
            },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
    }

    private async Task<Guid> PendingTaskAsync(Guid separation)
    {
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.separations where id = $1", Ct, separation);
        return await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at desc limit 1", Ct, instance);
    }

    private async Task ApproveAsync(Guid approver, Guid separation)
    {
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(separation)}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private Task<string> StatusAsync(Guid separation) => _h.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, separation);

    private Task<string> EmploymentStatusAsync(Guid employment) => _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, employment);

    private async Task<JsonElement> DetailAsync(Guid viewer, Guid separation)
    {
        var got = await _h.GetAsync(viewer, $"{Separations}/{separation}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<Guid> RecordAsync(ReportOrg o, Guid employment, string kind, int lastDayIn, string? reason = null)
    {
        var made = await _h.PostAsync(o.Hr, Separations, new { employmentId = employment, kind, lastWorkingDay = Iso(o.Today.AddDays(lastDayIn)), exitReasonCode = reason, note = "Recorded by HR" }, Ct);
        Assert.True(made.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private static async Task RunJobAsync(JobRig rig, JobWorker worker, string job)
    {
        await rig.QueueAsync(job, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
    }

    [Fact]
    public async Task R2600_FR_HRM_ONB_05_FR_KRN_IAM_12_exit_data_needs_its_right_for_the_person_who_left()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, _) = await o.HireAsync();
        var id = await RecordAsync(o, employment, "termination", 10, "relocation");
        var exit = await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { isRehireEligible = true, rehireNote = "Welcome back" }, Ct);
        Assert.True(exit.Status == HttpStatusCode.OK, exit.Body);
        var reader = await _h.UserAsync(Ct);
        await _h.GiveAsync(reader, null, Ct, "hrm.separations.read", "hrm.employments.read");
        await _h.GiveElsewhereAsync(reader, "hr_admin", Ct);
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(reader, id)).GetProperty("separation").GetProperty("rehireNote").ValueKind);
        await _h.GiveAsync(reader, o.Company, Ct, "hrm.separations.exit_data");
        Assert.Equal("Welcome back", (await DetailAsync(reader, id)).GetProperty("separation").GetProperty("rehireNote").GetString());
    }

    [Fact]
    public async Task S125b_FR_HRM_ONB_03_an_employee_resigns_with_a_thirty_day_notice_and_asks_to_go_after_twenty_the_route_is_manager_then_HR_and_nobody_accepts_their_own()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoticeAsync(o, 30);
        await OffboardingAsync(o);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);

        var submitted = await _h.PostAsync(user, Separations, new { requestedLastDay = Iso(o.Today.AddDays(20)), exitReasonCode = "relocation", note = "Moving to another city" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var id = submitted.Json.GetProperty("id").GetGuid();
        Assert.Equal("resignation", submitted.Json.GetProperty("kind").GetString());
        Assert.Equal(30, submitted.Json.GetProperty("noticePeriodDays").GetInt32());
        Assert.Equal(Iso(o.Today.AddDays(20)), submitted.Json.GetProperty("lastWorkingDay").GetString());
        Assert.Equal(10, submitted.Json.GetProperty("noticeShortfallDays").GetInt32());
        Assert.Equal("submitted", submitted.Json.GetProperty("status").GetString());
        Assert.True(submitted.Json.GetProperty("mine").GetBoolean());

        // The employee sees the status and the notice on their own page; a second resignation is refused while one is open.
        var mine = await _h.GetAsync(user, "/api/hrm/my/separation", Ct);
        Assert.Equal(id, mine.Json.GetProperty("separation").GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, Separations, new { requestedLastDay = Iso(o.Today.AddDays(25)) }, Ct)).Status);

        // The line manager decides first; the employee can never decide their own (FR-XM-32); then HR.
        var task = await PendingTaskAsync(id);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(manager, await _h.ScalarAsync<Guid>("select assignee_user_id from wf.workflow_tasks where id = $1", Ct, task));
        await ApproveAsync(manager, id);
        Assert.Equal("submitted", await StatusAsync(id));
        Assert.Equal("active", await EmploymentStatusAsync(employment));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{await PendingTaskAsync(id)}/approve", new { comment = "mine" }, Ct)).Status);
        await ApproveAsync(o.Approver, id);
        Assert.Equal("accepted", await StatusAsync(id));
        Assert.Equal("on_notice", await EmploymentStatusAsync(employment));

        // The offboarding checklist started with the last working day as its anchor and the clearance items are open for the contract.
        var checklists = (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{employment}/checklists", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        var offboarding = Assert.Single(checklists, c => c.GetProperty("kind").GetString() == "offboarding");
        Assert.Equal(id, offboarding.GetProperty("separationId").GetGuid());
        Assert.Equal(Iso(o.Today.AddDays(20)), offboarding.GetProperty("anchorDate").GetString());
        var clearance = (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{employment}/clearance", Ct)).Json;
        Assert.False(clearance.GetProperty("complete").GetBoolean());
        Assert.Equal(2, clearance.GetProperty("items").EnumerateArray().Count(i => i.GetProperty("source").GetString() == "clearance"));
        Assert.Equal(id, clearance.GetProperty("separationId").GetGuid());

        // The employee sees the accepted status; the rehire fields are HR's alone.
        var own = await DetailAsync(user, id);
        Assert.Equal("accepted", own.GetProperty("separation").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, own.GetProperty("openItems").ValueKind);
        var exit = await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { exitReasonCode = "relocation", isRehireEligible = true, rehireNote = "Welcome back", rowVersion = (long?)null }, Ct);
        Assert.True(exit.Status == HttpStatusCode.OK, exit.Body);
        Assert.True((await DetailAsync(o.Hr, id)).GetProperty("separation").GetProperty("isRehireEligible").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(user, id)).GetProperty("separation").GetProperty("isRehireEligible").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(manager, id)).GetProperty("separation").GetProperty("rehireNote").ValueKind);

        // The shortfall can be waived by HR, with a reason.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { waiveShortfallReason = " " }, Ct)).Status);
        var waived = await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { waiveShortfallReason = "Handover finished early" }, Ct);
        Assert.True(waived.Status == HttpStatusCode.OK, waived.Body);
        Assert.Equal("Handover finished early", waived.Json.GetProperty("shortfallWaivedReason").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { exitReasonCode = "not_in_the_list" }, Ct)).Status);
    }

    [Fact]
    public async Task S125b_FR_HRM_ONB_03_without_a_notice_policy_a_resignation_is_refused_and_a_withdrawn_request_leaves_the_employment_alone()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, user) = await o.HireAsync("employee");
        var refused = await _h.PostAsync(user, Separations, new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status); // no number is invented (AS-4)
        Assert.Contains("no_notice_policy", refused.Body, StringComparison.Ordinal);

        // With a policy: submit, then withdraw through the kernel's withdraw of the request (before acceptance).
        await NoticeAsync(o, 14);
        var submitted = await _h.PostAsync(user, Separations, new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var id = submitted.Json.GetProperty("id").GetGuid();
        Assert.Equal(Iso(o.Today.AddDays(14)), submitted.Json.GetProperty("lastWorkingDay").GetString());
        Assert.Equal(JsonValueKind.Null, submitted.Json.GetProperty("noticeShortfallDays").ValueKind);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.separations where id = $1", Ct, id);
        var withdrawn = await _h.PostAsync(user, $"/api/wf/instances/{instance}/withdraw", new { reason = "changed my mind" }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal("withdrawn", await StatusAsync(id));
        Assert.Equal("active", await EmploymentStatusAsync(employment));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.checklists where separation_id = $1", Ct, id));

        // A rejected one ends as rejected; the person can resign again afterwards.
        var again = await _h.PostAsync(user, Separations, new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        var second = again.Json.GetProperty("id").GetGuid();
        var rejected = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await PendingTaskAsync(second)}/reject", new { comment = "please stay" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", await StatusAsync(second));
        Assert.Equal("active", await EmploymentStatusAsync(employment));
    }

    [Fact]
    public async Task S125b_FR_HRM_ONB_06_a_retirement_recorded_by_HR_goes_to_HR_only_proposes_its_letters_and_a_company_can_skip_approval()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await OffboardingAsync(o);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);

        // The employee cannot record an exit for someone else; a manager cannot either; the kind is checked.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, Separations, new { employmentId = managerEmployment, kind = "retirement", lastWorkingDay = Iso(o.Today.AddDays(5)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(manager, Separations, new { employmentId = employment, kind = "termination", lastWorkingDay = Iso(o.Today.AddDays(5)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Separations, new { employmentId = employment, kind = "banished", lastWorkingDay = Iso(o.Today.AddDays(5)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Separations, new { employmentId = employment, kind = "retirement" }, Ct)).Status);

        var id = await RecordAsync(o, employment, "retirement", 10);
        // The line manager does not decide a retirement: one step, HR's.
        var task = await PendingTaskAsync(id);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = (select workflow_instance_id from hrm.separations where id = $1)", Ct, id));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(manager, $"/api/wf/tasks/{task}/approve", new { comment = "not mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        await ApproveAsync(o.Approver, id);
        Assert.Equal("accepted", await StatusAsync(id));

        var detail = await DetailAsync(o.Hr, id);
        Assert.Equal(["relieving", "experience"], detail.GetProperty("letters").EnumerateArray().Select(l => l.GetProperty("letterType").GetString()));
        var draft = await _h.PostAsync(o.Approver, $"{Separations}/{id}/letters/relieving", new { }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        Assert.Equal(draft.Json.GetProperty("letterId").GetGuid(), (await DetailAsync(o.Approver, id)).GetProperty("letters").EnumerateArray().First().GetProperty("draftLetterId").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Approver, $"{Separations}/{id}/letters/resignation_acceptance", new { }, Ct)).Status); // not proposed for a retirement

        // A company may record exits without approval: accepted at once, on notice, the checklist started.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.sep.recorded_exit_needs_approval", new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var (other, _) = await o.HireAsync("employee");
        var direct = await _h.PostAsync(o.Hr, Separations, new { employmentId = other, kind = "death", lastWorkingDay = Iso(o.Today), exitReasonCode = "death" }, Ct);
        Assert.Equal(HttpStatusCode.Created, direct.Status);
        Assert.Equal("accepted", direct.Json.GetProperty("status").GetString());
        Assert.Equal("on_notice", await EmploymentStatusAsync(other));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.checklists where employment_id = $1 and kind = 'offboarding'", Ct, other));
        Assert.Empty((await DetailAsync(o.Hr, direct.Json.GetProperty("id").GetGuid())).GetProperty("letters").EnumerateArray()); // death proposes none
    }

    [Fact]
    public async Task S171c_R_1748_an_exit_HR_recorded_is_hidden_from_the_person_until_it_is_accepted_and_what_HR_wrote_never_reaches_them()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoticeAsync(o, 14);
        var (employment, user) = await o.HireAsync("employee"); // no line manager: HR is the only step of every kind
        async Task<JsonElement> MineAsync() => (await _h.GetAsync(user, "/api/hrm/my/separation", Ct)).Json.GetProperty("separation");
        async Task HiddenAsync(Guid id)
        {
            Assert.Equal(JsonValueKind.Null, (await MineAsync()).ValueKind);
            Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(user, "/api/hrm/me/exit", Ct)).Json.GetProperty("separation").ValueKind);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Separations}/{id}", Ct)).Status);
        }

        // A termination and a resignation HR entered are both HR's records: while they wait the person sees nothing, and a resignation of their own is refused without saying why.
        foreach (var kind in new[] { "termination", "resignation" })
        {
            var waiting = await RecordAsync(o, employment, kind, 10, "relocation");
            await HiddenAsync(waiting);
            Assert.Equal("submitted", (await DetailAsync(o.Hr, waiting)).GetProperty("separation").GetProperty("status").GetString());
            var refused = await _h.PostAsync(user, Separations, new { }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Contains("errors.hrm.separations.contact_hr", refused.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("already_open", refused.Body, StringComparison.Ordinal);

            // Refused by the approver: the person is neither shown nor told that it ever was.
            var rejected = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await PendingTaskAsync(waiting)}/reject", new { comment = "no" }, Ct);
            Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
            await HiddenAsync(waiting);
            Assert.Equal(1L, await _h.ScalarAsync<long>(ClosedNotices + " and payload ->> 'employee_user_id' is null", Ct, waiting));
        }

        // Accepted: shown with its dates, without HR's reason and note; HR keeps both.
        var id = await RecordAsync(o, employment, "termination", 10, "relocation");
        await ApproveAsync(o.Approver, id);
        foreach (var shown in new[] { await MineAsync(), (await DetailAsync(user, id)).GetProperty("separation") })
        {
            Assert.Equal((id, "accepted"), (shown.GetProperty("id").GetGuid(), shown.GetProperty("status").GetString()));
            Assert.Equal(Iso(o.Today.AddDays(10)), shown.GetProperty("lastWorkingDay").GetString());
            Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (shown.GetProperty("exitReasonCode").ValueKind, shown.GetProperty("reasonNote").ValueKind));
        }

        var hr = (await DetailAsync(o.Hr, id)).GetProperty("separation");
        Assert.Equal(("relocation", "Recorded by HR"), (hr.GetProperty("exitReasonCode").GetString(), hr.GetProperty("reasonNote").GetString()));
    }

    [Fact]
    public async Task S171c_R_1748_a_persons_own_resignation_keeps_their_words_but_not_the_reason_or_waiver_HR_wrote_and_HR_staff_do_not_see_their_own_recorded_exit()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoticeAsync(o, 30);
        var (_, user) = await o.HireAsync("employee");
        async Task<JsonElement> MineAsync() => (await _h.GetAsync(user, "/api/hrm/my/separation", Ct)).Json.GetProperty("separation");
        var sent = await _h.PostAsync(user, Separations, new { requestedLastDay = Iso(o.Today.AddDays(20)), exitReasonCode = "relocation", note = "Moving to another city" }, Ct);
        var id = sent.Json.GetProperty("id").GetGuid();
        var mine = await MineAsync();
        Assert.Equal(("relocation", "Moving to another city"), (mine.GetProperty("exitReasonCode").GetString(), mine.GetProperty("reasonNote").GetString()));

        var corrected = await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { exitReasonCode = "death", rehireNote = "HR only", waiveShortfallReason = "HR waiver" }, Ct);
        Assert.True(corrected.Status == HttpStatusCode.OK, corrected.Body);
        mine = await MineAsync();
        Assert.Equal("Moving to another city", mine.GetProperty("reasonNote").GetString());
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("exitReasonCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("shortfallWaivedReason").ValueKind);

        // The person is still told when their own resignation is refused.
        var rejected = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await PendingTaskAsync(id)}/reject", new { comment = "please stay" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", (await MineAsync()).GetProperty("status").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>(ClosedNotices + " and payload ->> 'employee_user_id' = $2", Ct, id, user.ToString()));

        // An HR administrator whose own exit a colleague recorded finds it neither in the list, nor by its address, nor in the clearance.
        var (employment, staff) = await o.HireAsync("hr_admin");
        var own = await RecordAsync(o, employment, "termination", 10);
        Assert.Equal(0, (await _h.GetAsync(staff, $"{Separations}?employmentId={employment}", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(1, (await _h.GetAsync(o.Hr, $"{Separations}?employmentId={employment}", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(staff, $"{Separations}/{own}", Ct)).Status);
        var clearance = await _h.GetAsync(staff, $"/api/hrm/employments/{employment}/clearance", Ct);
        Assert.True(clearance.Status == HttpStatusCode.OK, clearance.Body);
        Assert.Equal(JsonValueKind.Null, clearance.Json.GetProperty("separationId").ValueKind);
        Assert.Equal(JsonValueKind.Null, clearance.Json.GetProperty("lastWorkingDay").ValueKind);
    }

    [Fact]
    public async Task S125b_FR_XM_29_the_clearance_contract_reports_open_clearance_items_and_open_approval_tasks_until_everything_is_closed()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoticeAsync(o, 7);
        await OffboardingAsync(o);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.PutAsync(admin, "/api/cfg/settings/hrm.sep.recorded_exit_needs_approval", new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);

        // The employee resigns: the manager now holds an approval task about them; then the manager leaves too (recorded by HR, accepted at once).
        var resignation = await _h.PostAsync(user, Separations, new { }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, resignation.Status);
        var managerExit = await RecordAsync(o, managerEmployment, "termination", 6);
        var open = (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{managerEmployment}/clearance", Ct)).Json;
        Assert.False(open.GetProperty("complete").GetBoolean());
        var items = open.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count(i => i.GetProperty("source").GetString() == "clearance" && i.GetProperty("blocking").GetBoolean()));
        var approval = Assert.Single(items, i => i.GetProperty("source").GetString() == "approval");
        Assert.Equal("hrm.separation", approval.GetProperty("detail").GetString());
        Assert.Equal("hrm.separation.open.approval_task", approval.GetProperty("titleKey").GetString());
        Assert.Equal("Return the laptop", items.First(i => i.GetProperty("source").GetString() == "clearance").GetProperty("title").GetProperty("en").GetString());

        // HR and payroll read it; an ordinary employee does not.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{managerEmployment}/clearance", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"/api/hrm/employments/{managerEmployment}/clearance", Ct)).Status);

        // Close the clearance items (HR claims and finishes its own, the manager does the employee-owned one): the approval task still blocks.
        foreach (var clearanceItem in items.Where(i => i.GetProperty("source").GetString() == "clearance"))
        {
            var taskId = clearanceItem.GetProperty("key").GetString();
            var holder = clearanceItem.GetProperty("detail").GetString() == "employee" ? manager : o.Approver;
            if (holder == o.Approver)
            {
                Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(holder, $"/api/hrm/checklist-tasks/{taskId}/claim", new { }, Ct)).Status);
            }

            var done = await _h.PostAsync(holder, $"/api/hrm/checklist-tasks/{taskId}/done", new { }, Ct);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }

        var stillOpen = (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{managerEmployment}/clearance", Ct)).Json;
        Assert.False(stillOpen.GetProperty("complete").GetBoolean());
        Assert.Equal(["approval"], stillOpen.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("source").GetString()));

        // Pass the task on (HR reassigns it): nothing is open and the contract says complete.
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where assignee_user_id = $1 and status = 'pending'", Ct, manager);
        var moved = await _h.PostAsync(admin, $"/api/wf/tasks/{task}/reassign", new { toUserId = o.Approver, reason = "leaving" }, Ct);
        Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
        var done2 = (await _h.GetAsync(o.Hr, $"/api/hrm/employments/{managerEmployment}/clearance", Ct)).Json;
        Assert.True(done2.GetProperty("complete").GetBoolean());
        Assert.Empty(done2.GetProperty("items").EnumerateArray());
        Assert.Equal(managerExit, done2.GetProperty("separationId").GetGuid());
    }

    [Fact]
    public async Task S125b_FR_HRM_EMP_17_on_the_day_after_the_last_working_day_the_employment_is_separated_the_user_waits_for_the_handover_and_a_completed_separation_is_never_reopened()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoticeAsync(o, 7);
        await OffboardingAsync(o);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.PutAsync(admin, "/api/cfg/settings/hrm.sep.recorded_exit_needs_approval", new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        var (plainEmployment, plain) = await o.HireAsync("employee");

        // The employee resigns (the manager holds the task); HR records the manager's and a colleague's exits for three days from now.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(user, Separations, new { }, Ct)).Status);
        var managerExit = await RecordAsync(o, managerEmployment, "termination", 3);
        var plainExit = await RecordAsync(o, plainEmployment, "end_of_contract", 3);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        // On the last working day itself nothing happens: the person is still at work.
        _h.Clock.Advance(TimeSpan.FromDays(3));
        await RunJobAsync(rig, worker, "hrm.separation_complete");
        Assert.Equal("accepted", await StatusAsync(managerExit));
        Assert.Equal("on_notice", await EmploymentStatusAsync(managerEmployment));

        // The day after: separated, the separation date is the last working day, the event is raised once, the separation is completed.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunJobAsync(rig, worker, "hrm.separation_complete");
        await RunJobAsync(rig, worker, "hrm.separation_complete"); // idempotent
        Assert.Equal("completed", await StatusAsync(managerExit));
        Assert.Equal("separated", await EmploymentStatusAsync(managerEmployment));
        Assert.Equal(Iso(o.Today.AddDays(-1)), (await _h.ScalarAsync<DateOnly>("select separation_date from hrm.employments where id = $1", Ct, managerEmployment)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.employee_separated' and aggregate_id = $1", Ct, managerEmployment));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.separation.completed' and aggregate_id = $1", Ct, managerExit));
        Assert.NotEqual(Guid.Empty, await _h.ScalarAsync<Guid>("select event_id from hrm.separations where id = $1", Ct, managerExit));

        // The manager still holds an approval task: the user is not disabled, HR is told instead; the person with nothing open is disabled at once, and the time is recorded.
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, manager));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.separation.handover_needed' and aggregate_id = $1", Ct, managerExit)); // at acceptance and again when the person left
        Assert.Equal("separated", await EmploymentStatusAsync(plainEmployment));
        Assert.Equal("disabled", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, plain));
        Assert.False(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, plainExit));
        Assert.True(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, managerExit));

        // The checklist reminders go on for the offboarding items of a separated employment (the overdue notice to HR).
        await RunJobAsync(rig, worker, "hrm.checklist_reminders");
        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.checklist.overdue' and payload->>'employee_no' = (select employee_no from hrm.employments where id = $1)", Ct, managerEmployment) > 0);

        // HR hands the task over; the next run disables the user and records when.
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where assignee_user_id = $1 and status = 'pending'", Ct, manager);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/wf/tasks/{task}/reassign", new { toUserId = o.Approver, reason = "left" }, Ct)).Status);
        await RunJobAsync(rig, worker, "hrm.separation_complete");
        Assert.Equal("disabled", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, manager));
        Assert.False(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, managerExit));

        // A completed separation is never reopened: not by SQL, not by a withdrawal; HR's exit data may still be recorded and the alumni list is HR's alone.
        var reopen = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.separations set status = 'accepted' where id = $1", Ct, managerExit));
        Assert.Equal("ck_separations_rules", reopen.ConstraintName);
        var late = await _h.PostAsync(o.Hr, $"{Separations}/{managerExit}/reverse", new { reason = "mistake" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Contains("not_accepted", late.Body, StringComparison.Ordinal);
        var exit = await _h.PutAsync(o.Hr, $"{Separations}/{managerExit}/exit-data", new { isRehireEligible = false, rehireNote = "Not eligible" }, Ct);
        Assert.True(exit.Status == HttpStatusCode.OK, exit.Body);
        var alumni = await _h.GetAsync(o.Hr, "/api/hrm/alumni", Ct);
        var alumnus = alumni.Json.GetProperty("items").EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == managerExit);
        Assert.False(alumnus.GetProperty("isRehireEligible").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(user, "/api/hrm/alumni", Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _h.GetAsync(manager, "/api/hrm/alumni", Ct)).Status); // the account ended above, and its sessions with it (R-3342)
    }

    [Fact]
    public async Task S125b_FR_HRM_EMP_17_a_company_that_keeps_the_user_after_separation_keeps_it_active()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var setting in new[] { "hrm.sep.recorded_exit_needs_approval", "hrm.user_link.disable_on_separation" })
        {
            var off = await _h.PutAsync(admin, "/api/cfg/settings/" + setting, new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);
            Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        }

        var (employment, user) = await o.HireAsync("employee");
        var exit = await RecordAsync(o, employment, "retirement", 1);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        _h.Clock.Advance(TimeSpan.FromDays(2));
        await RunJobAsync(rig, worker, "hrm.separation_complete");
        Assert.Equal("completed", await StatusAsync(exit));
        Assert.Equal("separated", await EmploymentStatusAsync(employment));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));
        Assert.True(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, exit));
    }

    [Fact]
    public async Task S125b_FR_XM_32_an_accepted_separation_is_withdrawn_only_through_a_second_person_before_the_last_working_day()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await OffboardingAsync(o);
        var (employment, _) = await o.HireAsync("employee");
        var id = await RecordAsync(o, employment, "retirement", 20);
        await ApproveAsync(o.Approver, id);
        Assert.Equal("on_notice", await EmploymentStatusAsync(employment));

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Separations}/{id}/reverse", new { reason = " " }, Ct)).Status);
        var asked = await _h.PostAsync(o.Hr, $"{Separations}/{id}/reverse", new { reason = "Recorded by mistake" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Separations}/{id}/reverse", new { reason = "again" }, Ct)).Status);
        Assert.True((await DetailAsync(o.Hr, id)).GetProperty("separation").GetProperty("reversePending").GetBoolean());
        Assert.Equal("accepted", await StatusAsync(id)); // nothing changes before the second person decides

        // The maker never approves their own request; another HR administrator does.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(o.Approver, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("withdrawn", await StatusAsync(id));
        Assert.Equal("active", await EmploymentStatusAsync(employment));
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.checklists where separation_id = $1", Ct, id));

        // The person can be given a new separation; the withdrawn one stays as it was.
        var next = await RecordAsync(o, employment, "termination", 5);
        Assert.NotEqual(id, next);
        Assert.Equal("withdrawn", await StatusAsync(id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Separations}/{id}/reverse", new { reason = "again" }, Ct)).Status);
    }

    [Fact]
    public async Task S125b_FR_HRM_ONB_12_the_manager_proposes_a_probation_outcome_and_HR_signs_it_off_extend_confirm_and_not_confirm_start_what_they_should()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Hr, o.Company, Ct, months: 3, extra: new { months = 3, extensionMonthsMax = 3 });
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (extendEmployment, extendUser) = await o.HireAsync("employee", managerEmployment);
        var (confirmEmployment, _) = await o.HireAsync("employee", managerEmployment);
        var (leaveEmployment, _) = await o.HireAsync("employee", managerEmployment);
        var (rejectEmployment, _) = await o.HireAsync("employee", managerEmployment);

        async Task<Guid> RecordOfAsync(Guid employment) => await _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1 and status in ('in_progress', 'extended')", Ct, employment);
        var extendRecord = await RecordOfAsync(extendEmployment);
        var end = await _h.ScalarAsync<DateOnly>("select end_date from hrm.probation_records where id = $1", Ct, extendRecord);

        // Who may propose: the manager of the person and HR, never the person themselves; the outcome is checked.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(extendUser, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "confirm" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "promote" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "extend", extendTo = Iso(end.AddMonths(4)) }, Ct)).Status); // beyond the policy's longest extension
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "extend", extendTo = Iso(end) }, Ct)).Status);

        // Extend by two months: nothing changes until HR signs it off; a second proposal waits behind the first.
        var proposed = await _h.PostAsync(manager, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "extend", extendTo = Iso(end.AddMonths(2)), comments = "Needs more time on the systems" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, proposed.Status);
        Assert.True(await _h.ScalarAsync<bool>("select extended_to is null from hrm.probation_records where id = $1", Ct, extendRecord));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(manager, $"/api/hrm/probations/{extendRecord}/proposal", new { outcome = "confirm" }, Ct)).Status);
        var waiting = (await _h.GetAsync(o.Hr, "/api/hrm/probations?waiting=true", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(waiting, p => p.GetProperty("id").GetGuid() == extendRecord && p.GetProperty("waiting").GetBoolean());
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, extendRecord);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(manager, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status); // the proposer never signs off
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(extendUser, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        Assert.Equal("extended", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, extendRecord));
        Assert.Equal(Iso(end.AddMonths(2)), (await _h.ScalarAsync<DateOnly>("select extended_to from hrm.probation_records where id = $1", Ct, extendRecord)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        async Task SignOffAsync(Guid record, bool approve)
        {
            var wf = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.probation_records where id = $1", Ct, record);
            var t = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, wf);
            var answer = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{t}/{(approve ? "approve" : "reject")}", new { comment = approve ? "agreed" : "not yet" }, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        }

        // Confirm: a confirmation event takes the employment out of probation.
        var confirmRecord = await RecordOfAsync(confirmEmployment);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{confirmRecord}/proposal", new { outcome = "confirm", comments = "Good work" }, Ct)).Status);
        await SignOffAsync(confirmRecord, approve: true);
        Assert.Equal("confirmed", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, confirmRecord));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and kind = 'confirmation' and status = 'effective'", Ct, confirmEmployment));
        Assert.False(await _h.ScalarAsync<bool>("select confirmation_date is null from hrm.employments where id = $1", Ct, confirmEmployment));

        // A rejected sign-off clears the proposal so the manager can propose again.
        var rejectRecord = await RecordOfAsync(rejectEmployment);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{rejectRecord}/proposal", new { outcome = "confirm" }, Ct)).Status);
        await SignOffAsync(rejectRecord, approve: false);
        Assert.Equal("in_progress", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, rejectRecord));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{rejectRecord}/proposal", new { outcome = "extend", extendTo = Iso(end.AddMonths(1)) }, Ct)).Status);

        // Not confirm needs comments and starts a separation of kind termination on its own route (another HR decides it: the one who signed off the probation is its requester).
        var leaveRecord = await RecordOfAsync(leaveEmployment);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"/api/hrm/probations/{leaveRecord}/proposal", new { outcome = "not_confirm" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{leaveRecord}/proposal", new { outcome = "not_confirm", comments = "Targets missed" }, Ct)).Status);
        await SignOffAsync(leaveRecord, approve: true);
        Assert.Equal("not_confirmed", await _h.ScalarAsync<string>("select status from hrm.probation_records where id = $1", Ct, leaveRecord));
        var termination = await _h.ScalarAsync<Guid>("select id from hrm.separations where source_probation_id = $1", Ct, leaveRecord);
        Assert.Equal("termination", await _h.ScalarAsync<string>("select kind from hrm.separations where id = $1", Ct, termination));
        Assert.Equal("submitted", await StatusAsync(termination));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await PendingTaskAsync(termination)}/approve", new { comment = "mine" }, Ct)).Status);
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        await ApproveAsync(second, termination);
        Assert.Equal("accepted", await StatusAsync(termination));
        Assert.Equal("on_notice", await EmploymentStatusAsync(leaveEmployment));
    }
}
