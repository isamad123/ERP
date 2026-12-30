using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Checklists;

/// <summary>
/// Checklist templates, onboarding checklists and tasks (slice S1.25a; FR-HRM-ONB-01, ONB-04, FR-XM-32) through the real API, the real event dispatcher (the hire consumer), the real
/// job worker (the reminders) and a real PostgreSQL. Company dates come from the harness clock in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ChecklistTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Templates = "/api/hrm/checklist-setup/templates";
    private const string Tasks = "/api/hrm/checklist-tasks";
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
    private static readonly string[] Contract = ["contract"];
    private static readonly object[] NoObjects = [];

    private static object Item(string title, string kind, Guid? role, int offset, bool clearance = false, string? ur = null) =>
        new { id = (Guid?)null, title = ur is null ? (object)new { en = title } : new { en = title, ur }, ownerKind = kind, ownerRoleId = role, dueOffsetDays = offset, isClearance = clearance };

    private async Task<JsonElement> TemplateAsync(ReportOrg o, string code, int seq, object[] items, object? rule = null, string kind = "onboarding")
    {
        var made = await _h.PostAsync(o.Hr, Templates, new
        {
            companyId = o.Company, code, kind, name = new { en = "Template " + code, ur = "سانچہ " + code }, appliesRule = rule ?? new { conditions = NoObjects }, seq, items,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private static string Code() => "T" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<Guid> RoleIdAsync(string code) => await _h.ScalarAsync<Guid>("select id from iam.roles where code = $1", Ct, code);

    private async Task<Guid> ItUserAsync(Guid role, Guid company)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, role, company, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private async Task<JsonElement> ChecklistOfAsync(Guid viewer, Guid employment)
    {
        var got = await _h.GetAsync(viewer, $"/api/hrm/employments/{employment}/checklists", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json.GetProperty("items").EnumerateArray().Single();
    }

    private async Task DispatchAsync(JobRig rig)
    {
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 50; pass++)
        {
            if ((await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count == 0)
            {
                break;
            }
        }
    }

    private Task<long> OutboxAsync(string type, Guid aggregate) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, aggregate);

    private async Task<JsonElement[]> TasksOfAsync(Guid user, Guid employment)
    {
        var got = await _h.GetAsync(user, $"{Tasks}?employmentId={employment}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return [.. got.Json.GetProperty("items").EnumerateArray()];
    }

    private sealed record Rig(ReportOrg Org, Guid Hr, JsonElement Template, Guid ItRole, Guid ItUser, Guid ManagerEmployment, Guid ManagerUser, Guid Employment, Guid User, JsonElement Checklist);

    /// <summary>A company with a head-office template (IT laptop, manager welcome, employee forms, HR contract), a manager, a hire of a permanent employee and the dispatched hire event.</summary>
    private async Task<Rig> HireAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var it = await _h.RoleAsync(Ct, ["hrm.checklist_items.read", "hrm.checklist_items.update"]);
        var itUser = await ItUserAsync(it, o.Company);
        var hr = await RoleIdAsync("hr_admin");
        var template = await TemplateAsync(o, Code(), 1,
        [
            Item("Issue a laptop", "it", it, 0, ur: "لیپ ٹاپ جاری کریں"),
            Item("Welcome the new colleague", "manager", null, 1),
            Item("Fill in the joining forms", "employee", null, 3),
            Item("Sign the contract", "hr", hr, 7),
        ], new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } });
        var (managerEmployment, managerUser) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        return new Rig(o, o.Hr, template, it, itUser, managerEmployment, managerUser, employment, user, await ChecklistOfAsync(o.Hr, employment));
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_a_hire_makes_the_matching_onboarding_checklist_with_due_dates_from_joining_owners_by_kind_and_a_notification_for_each_owner()
    {
        var r = await HireAsync();
        var checklist = r.Checklist;
        Assert.Equal("onboarding", checklist.GetProperty("kind").GetString());
        Assert.Equal("open", checklist.GetProperty("status").GetString());
        Assert.Equal(r.Template.GetProperty("code").GetString(), checklist.GetProperty("templateCode").GetString());
        var joining = r.Org.Today.AddDays(-90);
        var items = checklist.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        Assert.Equal([0, 1, 3, 7], items.Select(i => DateOnly.Parse(i.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture).DayNumber - joining.DayNumber));
        Assert.Equal(4, checklist.GetProperty("progress").GetProperty("total").GetInt32());

        // Owners: the line manager and the employee by user, the IT and HR items wait in their roles' queues (unclaimed).
        Assert.Equal(["Fill in the joining forms"], (await TasksOfAsync(r.User, r.Employment)).Select(t => t.GetProperty("title").GetProperty("en").GetString()));
        Assert.Equal(["Welcome the new colleague"], (await TasksOfAsync(r.ManagerUser, r.Employment)).Select(t => t.GetProperty("title").GetProperty("en").GetString()));
        var itTasks = await TasksOfAsync(r.ItUser, r.Employment);
        Assert.Equal("Issue a laptop", Assert.Single(itTasks).GetProperty("title").GetProperty("en").GetString());
        Assert.True(itTasks[0].GetProperty("unclaimed").GetBoolean());
        Assert.Equal("لیپ ٹاپ جاری کریں", itTasks[0].GetProperty("title").GetProperty("ur").GetString());

        // One notification for each owner or role at creation; the IT notification names the role of its holders.
        var id = checklist.GetProperty("id").GetGuid();
        Assert.Equal(4, await OutboxAsync("hrm.checklist.task_assigned", id));
        Assert.Equal(r.User.ToString(), await _h.ScalarAsync<string>("select payload->>'owner_user_id' from hrm.outbox_messages where event_type = 'hrm.checklist.task_assigned' and aggregate_id = $1 and payload->>'owner_user_id' = $2", Ct, id, r.User.ToString()));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.checklist.task_assigned' and aggregate_id = $1 and payload->'role_codes' ? (select code from iam.roles where id = $2)", Ct, id, r.ItRole));

        // The checklist is made once: a second start by HR is refused and the dispatched event does not make another.
        var again = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/checklists", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_the_first_matching_template_wins_an_empty_rule_matches_everyone_and_a_later_template_change_does_not_touch_a_made_checklist()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var specific = await TemplateAsync(o, Code(), 1, [Item("Contractor pass", "employee", null, 0)], new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Contract } } });
        var general = await TemplateAsync(o, Code(), 2, [Item("Welcome pack", "employee", null, 0)]);
        var (employment, _) = await o.HireAsync("employee");
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        var made = await ChecklistOfAsync(o.Hr, employment);
        Assert.Equal(general.GetProperty("code").GetString(), made.GetProperty("templateCode").GetString());
        Assert.Equal("Welcome pack", made.GetProperty("items")[0].GetProperty("title").GetProperty("en").GetString());

        // HR changes the general template; the made checklist keeps its own copy of the item.
        var changed = await _h.PutAsync(o.Hr, $"{Templates}/{general.GetProperty("id").GetGuid()}", new
        {
            name = new { en = "Renamed" }, appliesRule = new { conditions = NoObjects }, seq = 2, rowVersion = general.GetProperty("rowVersion").GetInt64(),
            items = new[] { Item("A different task", "employee", null, 5) },
        }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal("A different task", changed.Json.GetProperty("items")[0].GetProperty("title").GetProperty("en").GetString());
        var after = await ChecklistOfAsync(o.Hr, employment);
        Assert.Equal("Welcome pack", after.GetProperty("items")[0].GetProperty("title").GetProperty("en").GetString());

        // A stale version is refused; a retired template makes no new checklist; the specific one still matches contract staff only.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(o.Hr, $"{Templates}/{general.GetProperty("id").GetGuid()}", new
        {
            name = new { en = "Renamed again" }, appliesRule = new { conditions = NoObjects }, rowVersion = general.GetProperty("rowVersion").GetInt64(), items = new[] { Item("x", "employee", null, 0) },
        }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.DeleteAsync(o.Hr, $"{Templates}/{general.GetProperty("id").GetGuid()}", Ct)).Status);
        var (second, _) = await o.HireAsync("employee");
        await DispatchAsync(rig);
        Assert.Empty((await _h.GetAsync(o.Hr, $"/api/hrm/employments/{second}/checklists", Ct)).Json.GetProperty("items").EnumerateArray());
        var none = await _h.PostAsync(o.Hr, $"/api/hrm/employments/{second}/checklists", new { }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.Contains("templateId", none.Body, StringComparison.Ordinal);
        var chosen = await _h.PostAsync(o.Hr, $"/api/hrm/employments/{second}/checklists", new { templateId = specific.GetProperty("id").GetGuid() }, Ct); // HR may choose a template the rule would not
        Assert.True(chosen.Status == HttpStatusCode.Created, chosen.Body);
        Assert.Equal(specific.GetProperty("code").GetString(), chosen.Json.GetProperty("templateCode").GetString());
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_template_checks_a_role_is_needed_for_role_kinds_clearance_only_offboarding_codes_are_unique_and_there_is_a_permission_for_each_write()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        object Body(object items, string? code = null, string kind = "onboarding") => new { companyId = o.Company, code = code ?? Code(), kind, name = new { en = "T" }, appliesRule = new { conditions = NoObjects }, items };
        var noRole = await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("Laptop", "it", null, 0) }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noRole.Status);
        Assert.Contains("ownerRoleId", noRole.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("Laptop", "it", Guid.NewGuid(), 0) }), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("Clearance", "employee", null, 0, clearance: true) }), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("Far away", "employee", null, 400) }), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Templates, Body(NoObjects), Ct)).Status);
        var clearance = await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("Return the laptop", "employee", null, 0, clearance: true) }, kind: "offboarding"), Ct);
        Assert.True(clearance.Status == HttpStatusCode.Created, clearance.Body);
        var code = Code();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("One", "employee", null, 0) }, code), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, Templates, Body(new[] { Item("One", "employee", null, 0) }, code.ToLowerInvariant()), Ct)).Status);

        // An employee, a manager and a user with no role cannot write templates; the list needs the read permission.
        var (_, employee) = await o.HireAsync("employee");
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Templates, Body(new[] { Item("One", "employee", null, 0) }), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Templates, Ct)).Status);
        var listed = await _h.GetAsync(o.Hr, $"{Templates}?kind=offboarding", Ct);
        Assert.Contains(listed.Json.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetGuid() == clearance.Json.GetProperty("id").GetGuid());
        Assert.Equal(1, clearance.Json.GetProperty("items").GetArrayLength());
        Assert.True(clearance.Json.GetProperty("items")[0].GetProperty("isClearance").GetBoolean());
    }

    /// <summary>X2 (R-3477): the right to waive is asked for the company of the checklist, whatever else the person may do there.</summary>
    [Fact]
    public async Task X2_R3477_FR_KRN_IAM_12_a_task_is_waived_by_whoever_holds_the_right_for_the_checklists_company()
    {
        var r = await HireAsync();
        var task = (await _h.GetAsync(r.Hr, $"{Tasks}?mine=false&checklistId={r.Checklist.GetProperty("id").GetGuid()}&pageSize=200", Ct)).Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleAsync(Ct, ["hrm.checklists.read", "hrm.checklists.update", "hrm.checklist_items.read", "hrm.checklist_items.update"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(elsewhere, await RoleIdAsync("hr_admin"), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(elsewhere, $"{Tasks}/{task}/waive", new { note = "not here" }, Ct)).Status);
        await _h.AssignAsync(elsewhere, await RoleIdAsync("hr_admin"), r.Org.Company, _h.Today.AddDays(-1), null, Ct);
        var waived = await _h.PostAsync(elsewhere, $"{Tasks}/{task}/waive", new { note = "done at the interview" }, Ct);
        Assert.True(waived.Status == HttpStatusCode.OK, waived.Body);
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_FR_XM_32_an_owner_claims_finishes_or_marks_not_applicable_their_tasks_and_HR_waives_with_a_reason_but_never_on_its_own_checklist_and_the_checklist_completes()
    {
        var r = await HireAsync();
        var id = r.Checklist.GetProperty("id").GetGuid();
        var laptop = (await TasksOfAsync(r.ItUser, r.Employment)).Single();
        var laptopId = laptop.GetProperty("id").GetGuid();

        // First to claim takes it; another holder of the role does not get it and sees nothing of it.
        var secondIt = await ItUserAsync(r.ItRole, r.Org.Company);
        var claimed = await _h.PostAsync(r.ItUser, $"{Tasks}/{laptopId}/claim", null, Ct);
        Assert.True(claimed.Status == HttpStatusCode.OK, claimed.Body);
        Assert.False(claimed.Json.GetProperty("unclaimed").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(secondIt, $"{Tasks}/{laptopId}/claim", null, Ct)).Status); // no longer in the queue
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(secondIt, $"{Tasks}/{laptopId}/done", new { }, Ct)).Status);
        Assert.Empty(await TasksOfAsync(secondIt, r.Employment));
        var done = await _h.PostAsync(r.ItUser, $"{Tasks}/{laptopId}/done", new { rowVersion = claimed.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("done", done.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.ItUser, $"{Tasks}/{laptopId}/done", new { }, Ct)).Status);

        // "Not applicable" needs a note; the employee cannot waive (no permission) and does not see the manager's task as theirs.
        var forms = (await TasksOfAsync(r.User, r.Employment)).Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.User, $"{Tasks}/{forms}/not-applicable", new { }, Ct)).Status);
        var na = await _h.PostAsync(r.User, $"{Tasks}/{forms}/not-applicable", new { note = "Forms were filled in at the interview" }, Ct);
        Assert.True(na.Status == HttpStatusCode.OK, na.Body);
        Assert.Equal("not_applicable", na.Json.GetProperty("status").GetString());
        Assert.Equal("Forms were filled in at the interview", na.Json.GetProperty("notes").GetString());
        var welcome = (await TasksOfAsync(r.ManagerUser, r.Employment)).Single().GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, $"{Tasks}/{welcome}/waive", new { note = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, $"{Tasks}/{welcome}/done", new { }, Ct)).Status);

        // G22 (A28): HR reads every task of somebody else's checklist only when it asks with mine=false; left out, the server answers HR's own tasks alone. The page is tested with this very answer.
        var all = (await _h.GetAsync(r.Hr, $"{Tasks}?mine=false&checklistId={id}&pageSize=200", Ct)).Json;
        Assert.Equal(4, all.GetProperty("total").GetInt32());
        Assert.Empty((await _h.GetAsync(r.Hr, $"{Tasks}?checklistId={id}&pageSize=200", Ct)).Json.GetProperty("items").EnumerateArray()); // this HR user owns none of them
        Web.WebAnswers.Same("checklist-tasks", all, "ownerKind", "status", "kind");

        // HR waives the manager's task with a reason, and never without one.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, $"{Tasks}/{welcome}/waive", new { }, Ct)).Status);
        var waived = await _h.PostAsync(r.Hr, $"{Tasks}/{welcome}/waive", new { note = "Manager is on leave; HR welcomed the colleague" }, Ct);
        Assert.True(waived.Status == HttpStatusCode.OK, waived.Body);
        Assert.Equal("waived", waived.Json.GetProperty("status").GetString());
        Assert.Equal(0, await OutboxCountAsync("hrm.checklist.completed", id));

        // HR cannot waive an item of its own checklist (FR-XM-32); closing the last item completes the checklist.
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await DispatchAsync(rig);
        }

        var own = (await _h.GetAsync(hrUser, $"/api/hrm/employments/{hrEmployment}/checklists", Ct)).Json.GetProperty("items").EnumerateArray().SingleOrDefault();
        Assert.NotEqual(JsonValueKind.Undefined, own.ValueKind);
        var ownHr = own.GetProperty("items").EnumerateArray().First(i => i.GetProperty("ownerKind").GetString() == "hr").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hrUser, $"{Tasks}/{ownHr}/waive", new { note = "I do not need this" }, Ct)).Status);

        var contract = (await _h.GetAsync(r.Hr, $"{Tasks}?mine=false&checklistId={id}&status=pending", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("hr", contract.GetProperty("ownerKind").GetString());
        var last = await _h.PostAsync(r.Hr, $"{Tasks}/{contract.GetProperty("id").GetGuid()}/waive", new { note = "Contract signed at the interview" }, Ct);
        Assert.True(last.Status == HttpStatusCode.OK, last.Body);
        var finished = await ChecklistOfAsync(r.Org.Hr, r.Employment);
        Assert.Equal("completed", finished.GetProperty("status").GetString());
        Assert.Equal(1, await OutboxCountAsync("hrm.checklist.completed", id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{Tasks}/{contract.GetProperty("id").GetGuid()}/waive", new { note = "again" }, Ct)).Status);
        Assert.Equal(4, finished.GetProperty("progress").GetProperty("closed").GetInt32());
    }

    private Task<long> OutboxCountAsync(string type, Guid aggregate) => OutboxAsync(type, aggregate);

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_reminders_go_before_and_on_the_due_date_once_each_HR_is_told_once_when_overdue_and_a_closed_task_is_left_alone()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        // Due three days from now: joining was 90 days ago, so the offset is 93.
        await TemplateAsync(o, Code(), 1, [Item("Hand in the photographs", "employee", null, 93), Item("Bank form", "employee", null, 200)]);
        var (employment, user) = await o.HireAsync("employee");
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        var worker = rig.Worker();
        var tasks = await TasksOfAsync(user, employment);
        var photos = tasks.Single(t => t.GetProperty("title").GetProperty("en").GetString() == "Hand in the photographs").GetProperty("id").GetGuid();
        var bank = tasks.Single(t => t.GetProperty("title").GetProperty("en").GetString() == "Bank form").GetProperty("id").GetGuid();

        async Task RunAsync()
        {
            await rig.QueueAsync("hrm.checklist_reminders", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.checklist.reminder", photos)); // 3 days before
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.checklist.reminder", photos)); // once for the stage
        _h.Clock.Advance(TimeSpan.FromDays(2));
        await RunAsync();
        Assert.Equal(2, await OutboxAsync("hrm.checklist.reminder", photos)); // 1 day before
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(3, await OutboxAsync("hrm.checklist.reminder", photos)); // the day itself
        Assert.Equal(0, await OutboxAsync("hrm.checklist.overdue", photos));
        Assert.Equal(user.ToString(), await _h.ScalarAsync<string>("select payload->>'owner_user_id' from hrm.outbox_messages where event_type = 'hrm.checklist.reminder' and aggregate_id = $1 limit 1", Ct, photos));
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.checklist.overdue", photos)); // told to HR once
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.checklist.overdue", photos));
        Assert.Equal(3, await OutboxAsync("hrm.checklist.reminder", photos));
        Assert.Equal(0, await OutboxAsync("hrm.checklist.overdue", bank)); // not yet due

        // The overdue flag shows in the owner's list; once the task is done nothing more is sent.
        Assert.True((await TasksOfAsync(user, employment)).Single(t => t.GetProperty("id").GetGuid() == photos).GetProperty("overdue").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Tasks}/{photos}/done", new { }, Ct)).Status);
        _h.Clock.Advance(TimeSpan.FromDays(3));
        await RunAsync();
        Assert.Equal(1, await OutboxAsync("hrm.checklist.overdue", photos));
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_a_company_can_switch_off_the_checklist_at_hire_and_HR_then_starts_it_by_hand_choosing_the_template()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var template = await TemplateAsync(o, Code(), 1, [Item("Fill in the joining forms", "employee", null, 0)]);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.onb.auto_create", new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var (employment, user) = await o.HireAsync("employee");
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        Assert.Empty((await _h.GetAsync(o.Hr, $"/api/hrm/employments/{employment}/checklists", Ct)).Json.GetProperty("items").EnumerateArray());

        var started = await _h.PostAsync(o.Hr, $"/api/hrm/employments/{employment}/checklists", new { templateId = template.GetProperty("id").GetGuid(), anchorDate = ReportOrg.Iso(o.Today) }, Ct);
        Assert.True(started.Status == HttpStatusCode.Created, started.Body);
        Assert.Equal(ReportOrg.Iso(o.Today), started.Json.GetProperty("items")[0].GetProperty("dueDate").GetString());
        Assert.Single(await TasksOfAsync(user, employment));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"/api/hrm/employments/{employment}/checklists", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"/api/hrm/employments/{employment}/checklists", new { kind = "offboarding" }, Ct)).Status); // S1.25b starts those

        // HR cancels it: its tasks leave the owner's list.
        var cancelled = await _h.PostAsync(o.Hr, $"/api/hrm/checklists/{started.Json.GetProperty("id").GetGuid()}/cancel", new { }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal("cancelled", cancelled.Json.GetProperty("status").GetString());
        Assert.Empty(await TasksOfAsync(user, employment));
    }

    [Fact]
    public async Task S125a_FR_HRM_ONB_01_who_sees_a_checklist_follows_the_data_scope_the_employee_and_manager_see_their_own_and_a_stranger_sees_nothing()
    {
        var r = await HireAsync();
        var (otherEmployment, other) = await r.Org.HireAsync("employee");
        var nobody = await _h.UserAsync(Ct);

        Assert.Single((await _h.GetAsync(r.User, $"/api/hrm/employments/{r.Employment}/checklists", Ct)).Json.GetProperty("items").EnumerateArray()); // the employee's own
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"/api/hrm/employments/{r.Employment}/checklists", Ct)).Status); // a colleague's: out of scope
        Assert.Single((await _h.GetAsync(r.ManagerUser, $"/api/hrm/employments/{r.Employment}/checklists", Ct)).Json.GetProperty("items").EnumerateArray()); // the manager's report
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"/api/hrm/employments/{r.Employment}/checklists", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Tasks, Ct)).Status);
        Assert.Equal(1, (await _h.GetAsync(r.User, "/api/hrm/onboarding/checklists", Ct)).Json.GetProperty("total").GetInt32()); // the employee's overview is their own checklist only

        // Only HR starts and cancels; the employee asking for someone else's tasks (mine=false) sees only what the scope allows.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, $"/api/hrm/employments/{otherEmployment}/checklists", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, $"/api/hrm/checklists/{r.Checklist.GetProperty("id").GetGuid()}/cancel", new { }, Ct)).Status);
        var wide = await _h.GetAsync(other, $"{Tasks}?mine=false&checklistId={r.Checklist.GetProperty("id").GetGuid()}", Ct);
        Assert.Equal(HttpStatusCode.OK, wide.Status);
        Assert.Empty(wide.Json.GetProperty("items").EnumerateArray());

        // HR's overview lists the checklist with its progress.
        var overview = await _h.GetAsync(r.Hr, $"/api/hrm/onboarding/checklists?employmentId={r.Employment}", Ct);
        Assert.Equal(1, overview.Json.GetProperty("total").GetInt32());
        Assert.Equal(4, overview.Json.GetProperty("items")[0].GetProperty("progress").GetProperty("total").GetInt32());
    }
}
