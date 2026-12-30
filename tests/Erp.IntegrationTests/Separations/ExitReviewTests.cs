#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Separations;

/// <summary>
/// The findings of the fresh review of slice S1.71c (<c>docs/reviews/S1.71-review.md</c> part c, R-1750 to R-1757), each through the real API, the real event dispatcher and a real PostgreSQL.
/// <b>Every name, day and text here is FICTIONAL and for tests only.</b>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExitReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Separations = "/api/hrm/separations";
    private const string HrNote = "TEST-HR-NOTE suspected of something";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string History(Guid separation) => $"/api/aud/history/hrm.separations/{separation}";

    private async Task<Guid> RecordAsync(ReportOrg o, Guid employment, string kind = "termination")
    {
        var made = await _h.PostAsync(o.Hr, Separations, new { employmentId = employment, kind, lastWorkingDay = Iso(o.Today.AddDays(10)), exitReasonCode = "relocation", note = HrNote }, Ct);
        Assert.True(made.Status == HttpStatusCode.Accepted, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task DecideAsync(ReportOrg o, Guid separation, string decision)
    {
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join hrm.separations s on s.workflow_instance_id = t.instance_id
            where s.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, separation);
        var done = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/{decision}", new { comment = "decided" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
    }

    /// <summary>Delivers every waiting event with the real dispatcher and gives the codes of the notices and messages the person has.</summary>
    private async Task<string[]> ToldAsync(Guid user)
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 50 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; pass++)
        {
        }

        return (await _h.ScalarAsync<string>("""
            select coalesce(string_agg(x.event_code, ' ' order by x.event_code), '') from (
                select event_code from ntf.in_app_items where user_id = $1 union select event_code from ntf.outbound_messages where user_id = $1) x
            """, Ct, user)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task<PersonalDataTable?> CopyAsync(ReportOrg o, Guid employment, Guid user) => (await SectionAsync(o, employment, user)).Tables.SingleOrDefault(t => t.Table == "hrm.separations");

    /// <summary>The HR part of the person's own data copy; no copy ever holds a word HR or a manager wrote about the exit or the probation.</summary>
    private async Task<PersonalDataSection> SectionAsync(ReportOrg o, Guid employment, Guid user)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        var section = await scope.ServiceProvider.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(x => x.ModuleCode == "hrm")
            .ExportAsync(new PersonalDataSubject(person, [employment], [user], o.Hr), Ct);
        Assert.DoesNotContain("TEST-HR-NOTE", string.Concat(section.Tables.SelectMany(t => t.Rows).Select(r => r.ToJsonString())), StringComparison.Ordinal);
        return section;
    }

    [Fact]
    public async Task S171c_review_H1_M2_nobody_reads_the_change_history_of_their_own_separation_and_the_data_copy_follows_the_same_rule()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, user) = await o.HireAsync("employee");

        var waiting = await RecordAsync(o, employment);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, History(waiting), Ct)).Status);
        var history = await _h.GetAsync(o.Approver, History(waiting), Ct); // HR keeps the history; the note and the reason stand on the separation itself, for whoever may read them there (R-3352)
        Assert.Equal(HttpStatusCode.OK, history.Status);
        Assert.NotEqual(0, history.Json.GetArrayLength());
        Assert.DoesNotContain("TEST-HR-NOTE", history.Body, StringComparison.Ordinal);
        Assert.Contains("TEST-HR-NOTE", (await _h.GetAsync(o.Approver, $"{Separations}/{waiting}", Ct)).Body, StringComparison.Ordinal);
        Assert.Null(await CopyAsync(o, employment, user));
        await DecideAsync(o, waiting, "reject");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, History(waiting), Ct)).Status);
        Assert.Null(await CopyAsync(o, employment, user));

        var accepted = await RecordAsync(o, employment);
        await DecideAsync(o, accepted, "approve");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, History(accepted), Ct)).Status);
        var copy = (await CopyAsync(o, employment, user))!;
        Assert.Equal(accepted.ToString(), Assert.Single(copy.Rows)["id"]!.GetValue<string>());
        Assert.Superset(new HashSet<string> { "reason_note", "exit_reason_code", "shortfall_waived_reason" }, copy.Withheld.Keys.ToHashSet());

        // Their own resignation: their words are in the copy, HR's reason and waiver are not, and the history stays closed.
        var (own, sender) = await o.HireAsync("employee");
        var sent = await _h.PostAsync(sender, Separations, new { requestedLastDay = Iso(o.Today.AddDays(20)), exitReasonCode = "relocation", note = "TEST-OWN-NOTE" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var id = sent.Json.GetProperty("id").GetGuid();
        Assert.Equal("relocation", Assert.Single((await CopyAsync(o, own, sender))!.Rows)["exit_reason_code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(o.Hr, $"{Separations}/{id}/exit-data", new { exitReasonCode = "death" }, Ct)).Status);
        var mine = (await CopyAsync(o, own, sender))!;
        Assert.Equal("TEST-OWN-NOTE", Assert.Single(mine.Rows)["reason_note"]!.GetValue<string>());
        Assert.False(mine.Rows[0].ContainsKey("exit_reason_code"));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(sender, History(id), Ct)).Status);

        // HR staff find no history of their own either.
        var (staffEmployment, staff) = await o.HireAsync("hr_admin");
        var theirs = await RecordAsync(o, staffEmployment);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(staff, History(theirs), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(staff, History(waiting), Ct)).Status);
    }

    [Fact]
    public async Task S171c_review_H2_M3_an_exit_HR_recorded_reaches_the_person_by_no_notice_or_message_until_it_is_accepted_HR_staff_included()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        foreach (var role in new[] { "employee", "hr_admin" })
        {
            foreach (var kind in new[] { "termination", "resignation" })
            {
                var (employment, user) = await o.HireAsync(role);
                await ToldAsync(user); // whatever the set-up raised
                await _h.ExecAsync("delete from ntf.in_app_items where user_id = $1", Ct, user);
                var separation = await RecordAsync(o, employment, kind);
                Assert.Empty(await ToldAsync(user));
                await DecideAsync(o, separation, "reject");
                Assert.Empty(await ToldAsync(user));

                var returned = await RecordAsync(o, employment, kind);
                await DecideAsync(o, returned, "return");
                Assert.Empty(await ToldAsync(user));
            }
        }

        // Accepted: one acceptance notice, and never "your request was approved" for something they did not ask for.
        var (accepted, leaver) = await o.HireAsync("employee");
        await DecideAsync(o, await RecordAsync(o, accepted), "approve");
        var told = await ToldAsync(leaver);
        Assert.Contains("hrm.separation.accepted", told);
        Assert.DoesNotContain(told, c => c.StartsWith("workflow.", StringComparison.Ordinal));

        // The person who sent their own resignation is the requester and still hears the answer; HR still hears of the others.
        var (_, sender) = await o.HireAsync("employee");
        var sent = await _h.PostAsync(sender, Separations, new { requestedLastDay = Iso(o.Today.AddDays(20)) }, Ct);
        await DecideAsync(o, sent.Json.GetProperty("id").GetGuid(), "reject");
        Assert.Contains("workflow.request_rejected", await ToldAsync(sender));
        Assert.Contains("hrm.separation.closed", await ToldAsync(o.Approver));
    }

    [Fact]
    public async Task S171c_review_M1_L3_an_offboarding_form_item_takes_no_other_form_than_the_confidential_one_and_HR_does_not_see_that_it_was_begun()
    {
        var l = await new ExitRig(_h).LeaverAsync();
        var item = (await _h.GetAsync(l.User, "/api/hrm/me/exit", Ct)).Json.GetProperty("interview").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "form").GetProperty("itemId").GetGuid();
        var form = await _h.ScalarAsync<Guid>("select f.id from hrm.form_definitions f join hrm.checklist_items i on i.action_ref = f.code where i.id = $1 and f.company_id = $2", Ct, item, l.Org.Company);
        var managerEmployment = await _h.ScalarAsync<Guid>("select id from hrm.employments where user_ref = $1", Ct, l.Manager);
        object Ordinary(Guid respondent, string context) => new { formId = form, subjectEmploymentId = l.Employment, respondentEmploymentId = respondent, contextType = context, contextId = item };
        foreach (var context in new[] { "onboarding", "probation", "review" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(l.Org.Hr, "/api/hrm/form-responses", Ordinary(l.Employment, context), Ct)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(l.Manager, "/api/hrm/form-responses", Ordinary(managerEmployment, context), Ct)).Status);
        }

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses where context_id = $1", Ct, item));

        // A draft of the time before the confidential context: it is never sent, and the leaver starts the exit form.
        var start = $"/api/hrm/checklist-tasks/{item}/start-form";
        var old = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.form_responses (id, company_id, form_version_id, subject_employment_id, respondent_employment_id, context_type, context_id, answers, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, f.company_id, f.active_version_id, $2, $2, 'onboarding', $3, '{"why": "TEST"}'::jsonb, 'draft', now(), $4, now(), $4, 1 from hrm.form_definitions f where f.id = $5
            """, Ct, old, l.Employment, item, l.User, form);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(l.User, $"/api/hrm/form-responses/{old}/submit", null, Ct)).Status);
        var started = await _h.PostAsync(l.User, start, null, Ct);
        var response = started.Json.GetProperty("responseId").GetGuid();
        Assert.NotEqual(old, response);
        Assert.Equal("exit", await _h.ScalarAsync<string>("select context_type from hrm.form_responses where id = $1", Ct, response));

        // Begun, not sent: the leaver finds it, HR does not.
        const string List = "/api/hrm/form-responses/mine?contextType=exit";
        Assert.Contains(response.ToString(), (await _h.GetAsync(l.User, List, Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(response.ToString(), (await _h.GetAsync(l.Org.Approver, List, Ct)).Body, StringComparison.Ordinal);

        // A template cannot ask anybody but the leaver for a form at the exit.
        var refused = await _h.PostAsync(l.Org.Hr, "/api/hrm/checklist-setup/templates", new
        {
            companyId = l.Org.Company, code = "T" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), kind = "offboarding", name = new { en = "Exit" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 2,
            items = new object[] { new { title = new { en = "Form" }, ownerKind = "manager", dueOffsetDays = 0, isClearance = false, actionKind = "form", actionRef = "ANY" } },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.checklists.form_owner_offboarding", refused.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S171c_review_M4_the_leavers_note_about_the_interview_is_read_by_HR_with_exit_data_and_not_by_the_line_manager()
    {
        const string Note = "TEST-MEETING-NOTE not with my manager please";
        var l = await new ExitRig(_h).LeaverAsync();
        var meeting = (await _h.GetAsync(l.User, "/api/hrm/me/exit", Ct)).Json.GetProperty("interview").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "meeting").GetProperty("itemId").GetGuid();
        var confirmed = await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{meeting}/done", new { note = Note }, Ct);
        Assert.True(confirmed.Status == HttpStatusCode.OK, confirmed.Body);

        var checklists = $"/api/hrm/employments/{l.Employment}/checklists";
        Assert.Contains("TEST-MEETING-NOTE", (await _h.GetAsync(l.User, checklists, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("TEST-MEETING-NOTE", (await _h.GetAsync(l.Org.Approver, checklists, Ct)).Body, StringComparison.Ordinal);
        var team = await _h.GetAsync(l.Manager, checklists, Ct);
        Assert.Equal(HttpStatusCode.OK, team.Status);
        Assert.Contains(meeting.ToString(), team.Body, StringComparison.Ordinal);
        foreach (var path in new[] { checklists, "/api/hrm/checklist-tasks", $"/api/aud/history/hrm.checklist_items/{meeting}", $"/api/hrm/separations/{l.Separation}" })
        {
            Assert.DoesNotContain("TEST-MEETING-NOTE", (await _h.GetAsync(l.Manager, path, Ct)).Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task S171c_R_1751_an_extended_probation_is_told_to_the_employee_alone_and_the_other_outcomes_by_no_notice()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Hr, o.Company, Ct, months: 3, extra: new { months = 3, extensionMonthsMax = 3 });
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        foreach (var outcome in new[] { "extend", "confirm", "not_confirm" })
        {
            var (employment, user) = await o.HireAsync("employee", managerEmployment);
            await ToldAsync(user); // whatever the set-up raised
            await _h.ExecAsync("delete from ntf.in_app_items where user_id = any($1)", Ct, new[] { user, manager });
            var record = await _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1", Ct, employment);
            var until = (await _h.ScalarAsync<DateOnly>("select end_date from hrm.probation_records where id = $1", Ct, record)).AddMonths(2);
            var proposed = await _h.PostAsync(manager, $"/api/hrm/probations/{record}/proposal", new { outcome, extendTo = outcome == "extend" ? Iso(until) : null, comments = "TEST-PROBATION-COMMENT" }, Ct);
            Assert.True(proposed.Status == HttpStatusCode.Accepted, proposed.Body);
            Assert.Empty(await ToldAsync(user));
            var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.probation_records p on p.workflow_instance_id = t.instance_id where p.id = $1 and t.status = 'pending'", Ct, record);
            var signed = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "TEST-PROBATION-COMMENT" }, Ct);
            Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
            Assert.Equal(outcome == "extend" ? ["hrm.probation.extended"] : [], await ToldAsync(user));
            Assert.DoesNotContain("hrm.probation.extended", await ToldAsync(manager));
            if (outcome == "extend")
            {
                var text = await _h.ScalarAsync<string>("select title || ' | ' || body || ' | ' || link from ntf.in_app_items where user_id = $1", Ct, user);
                Assert.StartsWith("Your probation now runs until ", text, StringComparison.Ordinal);
                Assert.Contains(until.Year.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
                Assert.EndsWith(" | /me/profile", text, StringComparison.Ordinal);
                Assert.DoesNotContain("TEST-PROBATION-COMMENT", text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task G30_R_1752_FR_HRM_ONB_12_the_notice_of_a_proposal_goes_to_HR_and_not_to_the_person_reviewed()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Hr, o.Company, Ct);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("hr_admin", managerEmployment);
        var (elsewhere, second) = await o.HireAsync("hr_admin"); // the same person, with a second employment and a user of its own
        await _h.ExecAsync("update hrm.employments set is_primary = false, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, employment, elsewhere);

        // Whatever other tests of this customer raised is delivered first: employee numbers repeat from company to company.
        await ToldAsync(user);
        await _h.ExecAsync("delete from ntf.in_app_items where user_id = any($1)", Ct, new[] { o.Approver, user, second });
        // Numbers of their own: an ordinary one exists in several companies of this customer, whose notices name it too.
        await _h.ExecAsync("update hrm.employments set employee_no = 'X' || upper(right(replace(id::text, '-', ''), 12)) where id = any($1)", Ct, new[] { employment, elsewhere });

        // Who has a notice that names this employment; with their role of HR both users hear of everybody else.
        async Task<(bool Hr, bool User, bool Second)> AboutAsync(Guid about, string code)
        {
            await ToldAsync(user);
            var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, about);
            async Task<bool> HasAsync(Guid who) => await _h.ScalarAsync<bool>("select exists (select 1 from ntf.in_app_items where user_id = $1 and event_code = $2 and (title || ' ' || body) like '%' || $3 || '%')", Ct, who, code, number);
            return (await HasAsync(o.Approver), await HasAsync(user), await HasAsync(second));
        }

        // Every company counts its people from one, and what the other tests of this class raised may arrive only now: it is delivered and forgotten first.
        await ToldAsync(user);
        await _h.ExecAsync("delete from ntf.in_app_items where user_id = any($1)", Ct, new[] { user, second, o.Approver });

        var record = await _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1", Ct, employment);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{record}/proposal", new { outcome = "confirm" }, Ct)).Status);
        Assert.Equal((true, false, false), await AboutAsync(employment, "hrm.probation.proposed"));

        // The same for an exit HR recorded, on either employment.
        await RecordAsync(o, elsewhere);
        Assert.Equal((true, false, false), await AboutAsync(elsewhere, "hrm.separation.submitted"));
    }

    [Fact]
    public async Task S171c_review_C1_the_data_copy_holds_no_word_of_an_exit_or_a_probation_in_the_events_or_the_probation_record_either()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Hr, o.Company, Ct, months: 3, extra: new { months = 3, extensionMonthsMax = 3 });
        var (managerEmployment, manager) = await o.HireAsync("line_manager");

        // A recorded exit that the daily job completed: its note stays on the separation (R-3352). The copy withholds the notes of an event, whoever wrote them.
        var (left, leaver) = await o.HireAsync("employee", managerEmployment);
        var made = await _h.PostAsync(o.Hr, Separations, new { employmentId = left, kind = "termination", lastWorkingDay = Iso(o.Today.AddDays(-1)), note = HrNote }, Ct);
        await DecideAsync(o, made.Json.GetProperty("id").GetGuid(), "approve");
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.QueueAsync("hrm.separation_complete", ct: Ct);
            await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        }

        Assert.Equal("none", await _h.ScalarAsync<string>("select coalesce(notes, 'none') from hrm.employment_events where employment_id = $1 and kind = 'separation'", Ct, left));
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            // Written directly: an event in force takes no change.
            await AccessHarness.ExecAsync(c, "alter table hrm.employment_events disable trigger tg_employment_events_fixed", Ct);
            await AccessHarness.ExecAsync(c, "update hrm.employment_events set notes = $2 where employment_id = $1 and kind = 'separation'", Ct, left, HrNote);
            await AccessHarness.ExecAsync(c, "alter table hrm.employment_events enable trigger tg_employment_events_fixed", Ct);
        }

        var events = (await SectionAsync(o, left, leaver)).Tables.Single(t => t.Table == "hrm.employment_events");
        Assert.Contains(events.Rows, r => r["kind"]!.GetValue<string>() == "separation" && !r.ContainsKey("notes"));
        Assert.True(events.Withheld.ContainsKey("notes"));

        // A probation: proposed, signed off with the termination waiting, and then accepted. The copy looks the same until the exit is accepted.
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        var record = await _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1", Ct, employment);
        async Task<string> ProbationAsync()
        {
            var table = (await SectionAsync(o, employment, user)).Tables.Single(t => t.Table == "hrm.probation_records");
            var row = Assert.Single(table.Rows);
            Assert.DoesNotContain(row, p => p.Key.StartsWith("propos", StringComparison.Ordinal) || p.Key == "workflow_instance_id");
            return (row["status"]?.GetValue<string>() ?? "withheld") + " " + string.Join(',', table.Withheld.Keys.Order(StringComparer.Ordinal));
        }

        var second = await _h.UserAsync(Ct, null, "hr_admin"); // the one who signed the probation off asked for the termination, so another HR administrator accepts it
        var running = await ProbationAsync();
        Assert.StartsWith("withheld ", running, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{record}/proposal", new { outcome = "not_confirm", comments = HrNote }, Ct)).Status);
        Assert.Equal(running, await ProbationAsync());
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.probation_records p on p.workflow_instance_id = t.instance_id where p.id = $1 and t.status = 'pending'", Ct, record);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        var termination = await _h.ScalarAsync<Guid>("select id from hrm.separations where source_probation_id = $1", Ct, record);
        Assert.Equal(running, await ProbationAsync());
        var waiting = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.separations s on s.workflow_instance_id = t.instance_id where s.id = $1 and t.status = 'pending'", Ct, termination);
        var accepted = await _h.PostAsync(second, $"/api/wf/tasks/{waiting}/approve", new { comment = "agreed" }, Ct);
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.StartsWith("not_confirmed ", await ProbationAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task S171c_review_C2_an_administrator_does_not_find_their_own_recorded_exit_in_the_request_monitor()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, admin) = await o.HireAsync("tenant_admin");
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.separations where id = $1", Ct, await RecordAsync(o, employment));
        var colleague = await _h.UserAsync(Ct, null, "tenant_admin");
        const string Monitor = "/api/wf/instances?documentType=hrm.separation";
        Assert.Contains(instance.ToString(), (await _h.GetAsync(colleague, Monitor, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(colleague, $"/api/wf/instances/{instance}", Ct)).Status);
        var own = await _h.GetAsync(admin, Monitor, Ct);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.DoesNotContain(instance.ToString(), own.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, $"/api/wf/instances/{instance}", Ct)).Status);
    }

    [Theory]
    [InlineData("system_admin")]
    [InlineData("tenant_admin")]
    [InlineData("auditor")]
    public async Task X3_R_1748_FR_HRM_ONB_03_no_list_record_history_or_log_tells_a_person_of_a_matter_they_are_not_told_of_yet(string role)
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await _h.ProbationAsync(o.Hr, o.Company, Ct);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        async Task<(Guid Employment, Guid User)> WithRoleAsync(Guid? above = null)
        {
            var hired = await o.HireAsync("employee", above);
            await _h.AssignAsync(hired.User, await _h.RoleIdAsync(role, Ct), null, _h.Today.AddDays(-1), null, Ct);
            return hired;
        }

        var (employment, user) = await WithRoleAsync();
        var (onTrial, second) = await WithRoleAsync(managerEmployment);
        var (_, colleague) = await WithRoleAsync();
        var numbers = new Dictionary<Guid, string>();
        foreach (var e in new[] { employment, onTrial })
        {
            numbers[e] = "X" + e.ToString("N")[^12..].ToUpperInvariant();
            await _h.ExecAsync("update hrm.employments set employee_no = $2 where id = $1", Ct, e, numbers[e]);
        }

        var separation = await RecordAsync(o, employment);
        var record = await _h.ScalarAsync<Guid>("select id from hrm.probation_records where employment_id = $1", Ct, onTrial);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(manager, $"/api/hrm/probations/{record}/proposal", new { outcome = "confirm" }, Ct)).Status);
        await ToldAsync(user);
        var exit = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.separations where id = $1", Ct, separation);
        var review = await _h.ScalarAsync<Guid>("select id from wf.workflow_instances where document_type = 'hrm.probation_review' and document_id = $1", Ct, record);

        // The log of sent messages: that a notice went out, never what it says, whoever reads it.
        var may = new Dictionary<Guid, bool>();
        foreach (var (who, number, code) in new[] { (user, numbers[employment], "hrm.separation.submitted"), (second, numbers[onTrial], "hrm.probation.proposed") })
        {
            var sent = await _h.GetAsync(who, $"/api/ntf/deliveries?eventCode={code}&limit=200", Ct);
            may[who] = sent.Status == HttpStatusCode.OK;
            if (!may[who])
            {
                continue;
            }

            Assert.DoesNotContain(number, sent.Body, StringComparison.Ordinal);
            var message = await _h.ScalarAsync<Guid>("select id from ntf.outbound_messages where event_code = $1 and payload::text like '%' || $2 || '%' limit 1", Ct, code, number); // the message itself names them
            Assert.NotEqual(Guid.Empty, message);
            var one = await _h.GetAsync(who, $"/api/ntf/deliveries/{message}", Ct);
            Assert.Equal(HttpStatusCode.OK, one.Status);
            Assert.True(one.Json.GetProperty("bodyWithheld").GetBoolean());
            Assert.DoesNotContain(number, one.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(separation.ToString(), one.Body, StringComparison.Ordinal);
        }

        Assert.True(may[user] || role == "auditor", role);

        // The plain lists, records and histories of the engine and the change log: a colleague with the same role finds the request, its person does not.
        string[] Lists(Guid request, Guid about) =>
        [
            $"/api/wf/workflow-instances?companyId={o.Company}&limit=200", $"/api/wf/workflow-tasks?instanceId={request}&limit=200", $"/api/wf/workflow-history?instanceId={request}&limit=200",
            $"/api/wf/workflow-instances/{request}", $"/api/aud/history/wf.workflow_instances/{request}", $"/api/aud/changes?entityType=wf.workflow_instances&entityId={request}",
            $"/api/aud/changes?entityId={about}", $"/api/aud/export?entityId={about}", $"/api/wf/instances?limit=200",
        ];
        foreach (var (who, request, about) in new[] { (user, exit, separation), (second, review, record) })
        {
            var found = 0;
            foreach (var address in Lists(request, about))
            {
                var theirs = await _h.GetAsync(colleague, address, Ct);
                var own = await _h.GetAsync(who, address, Ct);
                found += theirs.Status == HttpStatusCode.OK && Names(theirs.Body, request, about) ? 1 : 0;
                Assert.False(own.Status == HttpStatusCode.OK && Names(own.Body, request, about), $"{role} {address}: {own.Body}");
            }

            Assert.True(found >= (role == "system_admin" ? 0 : 5), $"{role}: a colleague found it in {found} places");
        }

        // Once it is accepted the person knows of it, and the lists follow.
        await DecideAsync(o, separation, "approve");
        Assert.Equal(role == "system_admin", !(await _h.GetAsync(user, $"/api/aud/changes?entityId={separation}", Ct)).Body.Contains(separation.ToString(), StringComparison.Ordinal));

        static bool Names(string body, Guid request, Guid about) => body.Contains(request.ToString(), StringComparison.OrdinalIgnoreCase) || body.Contains(about.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task S171c_review_L4_nobody_writes_the_exit_data_letters_or_withdrawal_of_their_own_exit()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, staff) = await o.HireAsync("hr_admin");
        var separation = await RecordAsync(o, employment);
        for (var round = 0; round < 2; round++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(staff, $"{Separations}/{separation}/exit-data", new { isRehireEligible = true }, Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(staff, $"{Separations}/{separation}/letters/relieving", new { }, Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(staff, $"{Separations}/{separation}/reverse", new { reason = "mine" }, Ct)).Status);
            if (round == 0)
            {
                await DecideAsync(o, separation, "approve");
            }
        }

        // A colleague asks to withdraw it: the person the exit is about cannot be the second one who approves.
        var asked = await _h.PostAsync(o.Hr, $"{Separations}/{separation}/reverse", new { reason = "Recorded in error" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.DoesNotContain(request.ToString(), (await _h.GetAsync(staff, "/api/iam/maker-checker-requests/pending", Ct)).Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(staff, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "yes" }, Ct)).Status);
        Assert.Equal("accepted", await _h.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, separation));
        var approved = await _h.PostAsync(o.Approver, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "yes" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }
}
