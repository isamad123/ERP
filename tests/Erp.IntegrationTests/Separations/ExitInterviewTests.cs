#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Separations;

/// <summary>
/// The leaver's own exit and the exit form (slice S1.71c, CR-189; FR-HRM-MOB-150, ONB-05, ONB-14, ONB-16, ONB-17) through the real API and a real PostgreSQL. <b>Every name, day and text here is
/// FICTIONAL and for tests only.</b>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExitInterviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Secret = "TEST-EXIT-ANSWER the shifts were too long";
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

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private sealed record Leaver(ReportOrg Org, Guid Manager, Guid Employment, Guid User, Guid Separation);

    private async Task<JsonElement> ExitAsync(Guid user, string query = "")
    {
        var got = await _h.GetAsync(user, "/api/hrm/me/exit" + query, Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<string> FormAsync(ReportOrg o)
    {
        var form = await _h.PostAsync(o.Hr, "/api/hrm/forms", new { companyId = o.Company, code = Code("EX"), nameI18n = new { en = "Exit form", ur = "رخصتی فارم" }, purpose = "custom" }, Ct);
        Assert.True(form.Status == HttpStatusCode.Created, form.Body);
        var id = form.Json.GetProperty("id").GetGuid();
        var draft = (await _h.GetAsync(o.Hr, $"/api/hrm/forms/{id}/detail", Ct)).Json.GetProperty("versions").EnumerateArray().Single();
        var version = draft.GetProperty("id").GetGuid();
        var schema = new
        {
            blocks = new object[]
            {
                // Open to every role on purpose: the exit context, not only the form's own sections, keeps the manager out.
                new { id = "s_all", kind = "section", label = new { en = "Leaving", ur = "رخصتی" }, access = new[] { "employee", "manager", "hr" } },
                new { id = "why", kind = "long_text", label = new { en = "Why are you leaving?", ur = "آپ کیوں جا رہے ہیں؟" }, mandatory = true },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(o.Hr, $"/api/hrm/form-versions/{version}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Hr, $"/api/hrm/form-versions/{version}/publish", null, Ct)).Status);
        return await _h.ScalarAsync<string>("select code from hrm.form_definitions where id = $1", Ct, id);
    }

    /// <summary>A person who resigned, accepted by their manager and HR, whose offboarding checklist asks for an exit form and an exit interview.</summary>
    private async Task<Leaver> LeaverAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var form = await FormAsync(o);
        var template = await _h.PostAsync(o.Hr, "/api/hrm/checklist-setup/templates", new
        {
            companyId = o.Company, code = Code("OF"), kind = "offboarding", name = new { en = "Offboarding", ur = "آف بورڈنگ" }, appliesRule = new { conditions = Array.Empty<object>() }, seq = 1,
            items = new object[]
            {
                new { title = new { en = "Exit form", ur = "رخصتی فارم" }, ownerKind = "employee", dueOffsetDays = -2, isClearance = false, actionKind = "form", actionRef = form },
                new { title = new { en = "Exit interview", ur = "رخصتی انٹرویو" }, ownerKind = "employee", dueOffsetDays = -1, isClearance = false, actionKind = "check_in" },
                new { title = new { en = "Hand over the files" }, ownerKind = "employee", dueOffsetDays = 0, isClearance = true },
            },
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", managerEmployment);
        var sent = await _h.PostAsync(user, "/api/hrm/separations", new { requestedLastDay = Iso(o.Today.AddDays(20)), exitReasonCode = "relocation" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var separation = sent.Json.GetProperty("id").GetGuid();
        foreach (var approver in new[] { manager, o.Approver })
        {
            var task = await _h.ScalarAsync<Guid>("""
                select t.id from wf.workflow_tasks t join hrm.separations s on s.workflow_instance_id = t.instance_id
                where s.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
                """, Ct, separation);
            var done = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }

        return new Leaver(o, manager, employment, user, separation);
    }

    private static JsonElement Entry(JsonElement exit, string kind) => exit.GetProperty("interview").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == kind);

    [Fact]
    public async Task S171c_FR_HRM_ONB_05_ONB_16_exit_answers_are_read_only_by_HR_with_exit_data_and_never_shown_back_to_the_leaver_or_to_the_manager()
    {
        var l = await LeaverAsync();
        var item = Entry(await ExitAsync(l.User), "form");
        Assert.Equal("not_started", item.GetProperty("form").GetString());
        var id = item.GetProperty("itemId").GetGuid();

        var started = await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{id}/start-form", null, Ct);
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        var response = started.Json.GetProperty("responseId").GetGuid();
        Assert.Equal("exit", await _h.ScalarAsync<string>("select context_type from hrm.form_responses where id = $1", Ct, response));

        // The leaver writes a draft and reads it; nobody else does, HR included, until it is sent.
        var detail = $"/api/hrm/form-responses/{response}/detail";
        var draft = await _h.GetAsync(l.User, detail, Ct);
        Assert.True(draft.Json.GetProperty("canEdit").GetBoolean());
        var version = draft.Json.GetProperty("rowVersion").GetInt64();
        foreach (var other in new[] { l.Org.Hr, l.Org.Approver, l.Manager })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, detail, Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(other, $"/api/hrm/form-responses/{response}/answers", new { answers = new { why = "changed" }, rowVersion = version }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(l.User, $"/api/hrm/form-responses/{response}/answers", new { answers = new { why = Secret }, rowVersion = version }, Ct)).Status);
        Assert.Contains(Secret, (await _h.GetAsync(l.User, detail, Ct)).Body, StringComparison.Ordinal);
        var submitted = await _h.PostAsync(l.User, $"/api/hrm/form-responses/{response}/submit", null, Ct);
        Assert.True(submitted.Status == HttpStatusCode.OK, submitted.Body);

        // No sign-off exists, so no approver is handed the form.
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_instances where document_id = $1", Ct, response));

        // The leaver sees "sent" and nothing more, on every address that knows the response.
        Assert.Equal("sent", Entry(await ExitAsync(l.User), "form").GetProperty("form").GetString());
        var shownBack = await _h.GetAsync(l.User, detail, Ct);
        Assert.Equal(("submitted", false), (shownBack.Json.GetProperty("status").GetString(), shownBack.Json.GetProperty("canEdit").GetBoolean()));
        Assert.Empty(shownBack.Json.GetProperty("form").GetProperty("blocks").EnumerateArray());
        foreach (var (who, path) in new[]
        {
            (l.User, detail), (l.User, "/api/hrm/form-responses/mine"), (l.User, "/api/hrm/me/exit"), (l.User, "/api/hrm/checklist-tasks?mine=true"), (l.User, "/api/hrm/my/separation"),
            (l.User, $"/api/aud/history/hrm.form_responses/{response}"), (l.Manager, detail), (l.Manager, "/api/hrm/form-responses/mine"),
            (l.Manager, $"/api/hrm/form-responses/mine?subjectEmploymentId={l.Employment}"), (l.Manager, $"/api/aud/history/hrm.form_responses/{response}"),
            (l.Manager, $"/api/hrm/separations/{l.Separation}"), (l.Org.Hr, $"/api/aud/history/hrm.form_responses/{response}"),
        })
        {
            Assert.DoesNotContain("TEST-EXIT-ANSWER", (await _h.GetAsync(who, path, Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(l.Manager, detail, Ct)).Status);
        Assert.DoesNotContain(response.ToString(), (await _h.GetAsync(l.Manager, "/api/hrm/form-responses/mine?contextType=exit", Ct)).Body, StringComparison.Ordinal);

        // A form designer without the exit data permission is not an authorised HR role; HR with it reads the answers, and the read is logged.
        var designer = await _h.UserAsync(Ct);
        await _h.AssignAsync(designer, await _h.RoleAsync(Ct, ["hrm.form_definitions.design", "hrm.form_responses.respond"], [("*", "all")], []), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(designer, detail, Ct)).Status);
        Assert.Contains(Secret, (await _h.GetAsync(l.Org.Approver, detail, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_id = $1 and user_id = $2", Ct, response, l.Org.Approver));

        // The item closes because the form was sent.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{id}/done", new { }, Ct)).Status);
    }

    [Fact]
    public async Task S171c_FR_HRM_ONB_16_an_exit_response_starts_only_for_the_leavers_own_offboarding_item_and_the_interview_day_is_confirmed_by_the_leaver()
    {
        var l = await LeaverAsync();
        var exit = await ExitAsync(l.User);
        var item = Entry(exit, "form").GetProperty("itemId").GetGuid();
        var form = await _h.ScalarAsync<Guid>("select f.id from hrm.form_definitions f join hrm.checklist_items i on i.action_ref = f.code where i.id = $1 and f.company_id = $2", Ct, item, l.Org.Company);
        object Body(Guid context) => new { formId = form, subjectEmploymentId = l.Employment, respondentEmploymentId = l.Employment, contextType = "exit", contextId = context };
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(l.User, "/api/hrm/form-responses", Body(Guid.NewGuid()), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(l.Org.Hr, "/api/hrm/form-responses", Body(item), Ct)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.form_responses where context_id = $1", Ct, item));

        var meeting = Entry(exit, "meeting");
        Assert.Equal(Iso(l.Org.Today.AddDays(19)), meeting.GetProperty("day").GetString());
        var confirmed = await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{meeting.GetProperty("itemId").GetGuid()}/done", new { note = "After lunch, please", rowVersion = meeting.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(confirmed.Status == HttpStatusCode.OK, confirmed.Body);
        Assert.Equal("done", Entry(await ExitAsync(l.User), "meeting").GetProperty("status").GetString());
    }

    [Fact]
    public async Task S171c_FR_HRM_MOB_150_the_exit_summary_works_out_the_notice_and_counts_what_is_open_without_titles_or_amounts()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var from = o.Today.AddYears(-5);
        var (policy, _) = await _h.ActivePolicyAsync(o.Hr, o.Company, "notice_period", new { bands = new[] { new { serviceMonthsFrom = 0, days = 30 } } }, from, Ct);
        var set = await _h.ActivateSetAsync(o.Hr, o.Company, "notice_period", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var (employment, user) = await o.HireAsync("employee");

        var before = await ExitAsync(user);
        Assert.True(before.GetProperty("mayResign").GetBoolean());
        Assert.Equal((30, Iso(o.Today.AddDays(30))), (before.GetProperty("notice").GetProperty("days").GetInt32(), before.GetProperty("notice").GetProperty("lastWorkingDay").GetString()));
        var asked = (await ExitAsync(user, $"?lastDay={Iso(o.Today.AddDays(12))}")).GetProperty("notice");
        Assert.Equal((Iso(o.Today.AddDays(12)), 18), (asked.GetProperty("lastWorkingDay").GetString(), asked.GetProperty("shortfallDays").GetInt32()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.separations where employment_id = $1", Ct, employment));

        // Sent: it can be taken back while it waits, through the request itself.
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(user, "/api/hrm/separations", new { requestedLastDay = Iso(o.Today.AddDays(12)) }, Ct)).Status);
        var waiting = await ExitAsync(user);
        Assert.False(waiting.GetProperty("mayResign").GetBoolean());
        var instance = waiting.GetProperty("separation").GetProperty("withdrawInstanceId").GetGuid();
        var withdrawn = await _h.PostAsync(user, $"/api/wf/instances/{instance}/withdraw", new { }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal("withdrawn", (await ExitAsync(user)).GetProperty("separation").GetProperty("status").GetString());

        // An exit HR records is not shown to the person while it still waits for a decision, and what HR wrote never is.
        var recorded = await _h.PostAsync(o.Hr, "/api/hrm/separations", new { employmentId = employment, kind = "termination", lastWorkingDay = Iso(o.Today.AddDays(5)), note = "TEST-HR-NOTE" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, recorded.Status);
        var hidden = await _h.GetAsync(user, "/api/hrm/me/exit", Ct);
        Assert.Equal("withdrawn", hidden.Json.GetProperty("separation").GetProperty("status").GetString());
        Assert.DoesNotContain("termination", hidden.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST-HR-NOTE", hidden.Body, StringComparison.Ordinal);

        var l = await LeaverAsync();
        var exit = await _h.GetAsync(l.User, "/api/hrm/me/exit", Ct);
        Assert.Equal(1, exit.Json.GetProperty("open").EnumerateArray().Single(x => x.GetProperty("source").GetString() == "clearance").GetProperty("count").GetInt32());
        Assert.Equal((3, 0), (exit.Json.GetProperty("checklist").GetProperty("total").GetInt32(), exit.Json.GetProperty("checklist").GetProperty("closed").GetInt32()));
        Assert.DoesNotContain("Hand over the files", exit.Body, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, exit.Json.GetProperty("settlement").ValueKind);
    }
}
