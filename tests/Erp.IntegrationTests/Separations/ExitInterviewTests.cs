#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Mobile;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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

    private Task<ExitLeaver> LeaverAsync() => new ExitRig(_h).LeaverAsync();

    private async Task<JsonElement> ExitAsync(Guid user, string query = "")
    {
        var got = await _h.GetAsync(user, "/api/hrm/me/exit" + query, Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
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
        return await action(scope.ServiceProvider);
    }

    private static JsonElement Entry(JsonElement exit, string kind) => exit.GetProperty("interview").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == kind);

    [Fact]
    public async Task G30_FR_HRM_ONB_05_the_leavers_task_list_says_when_the_exit_form_is_sent_and_tells_nobody_else()
    {
        var l = await LeaverAsync();
        async Task<JsonElement> TaskAsync(Guid user, string query) =>
            (await _h.GetAsync(user, "/api/hrm/checklist-tasks?pageSize=200" + query, Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("actionKind").GetString() == "form").Clone();
        var task = await TaskAsync(l.User, string.Empty);
        Assert.False(task.GetProperty("actionDone").GetBoolean());
        Web.WebAnswers.Same("leaver-tasks", (await _h.GetAsync(l.User, "/api/hrm/checklist-tasks?pageSize=200", Ct)).Json, "ownerKind", "status", "kind", "actionKind");
        var id = task.GetProperty("id").GetGuid();
        var early = await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{id}/done", new { rowVersion = task.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);

        var response = (await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{id}/start-form", null, Ct)).Json.GetProperty("responseId").GetGuid();
        var saved = await _h.PutAsync(l.User, $"/api/hrm/form-responses/{response}/answers", new { answers = new { why = Secret }, rowVersion = 1 }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(l.User, $"/api/hrm/form-responses/{response}/submit", null, Ct)).Status);
        Assert.True((await TaskAsync(l.User, string.Empty)).GetProperty("actionDone").GetBoolean());
        foreach (var other in new[] { l.Org.Hr, l.Org.Approver })
        {
            Assert.Equal(JsonValueKind.Null, (await TaskAsync(other, $"&mine=false&employmentId={l.Employment}")).GetProperty("actionDone").ValueKind);
        }

        Assert.DoesNotContain("\"actionDone\":true", (await _h.GetAsync(l.Manager, $"/api/hrm/checklist-tasks?mine=false&employmentId={l.Employment}", Ct)).Body, StringComparison.Ordinal);

        // HR, who reads several, is told whose form it is.
        Assert.Contains((await TaskAsync(l.User, string.Empty)).GetProperty("employeeNo").GetString()!, (await _h.GetAsync(l.Org.Approver, "/api/hrm/form-responses/mine?contextType=exit", Ct)).Body, StringComparison.Ordinal);

        // The task is closed, and the clearance no longer names it.
        string Open(string body) => body.Contains("Exit form", StringComparison.Ordinal) ? "open" : "closed";
        Assert.Equal("open", Open((await _h.GetAsync(l.Org.Approver, $"/api/hrm/employments/{l.Employment}/clearance", Ct)).Body));
        task = await TaskAsync(l.User, string.Empty);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(l.User, $"/api/hrm/checklist-tasks/{id}/done", new { rowVersion = task.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal("closed", Open((await _h.GetAsync(l.Org.Approver, $"/api/hrm/employments/{l.Employment}/clearance", Ct)).Body));
    }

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

        // The change log itself holds the rows of the form without the answers (review L2: read directly, an address that answers nobody proves nothing).
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.form_responses' and entity_id = $1", Ct, response) >= 2);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_id = $1 and (changes::text like '%TEST-EXIT-ANSWER%' or changes::text like '%\"answers\"%')", Ct, response));

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(l.Manager, detail, Ct)).Status);
        Assert.DoesNotContain(response.ToString(), (await _h.GetAsync(l.Manager, "/api/hrm/form-responses/mine?contextType=exit", Ct)).Body, StringComparison.Ordinal);

        // A form designer without the exit data permission is not an authorised HR role; HR with it reads the answers, and the read is logged.
        var designer = await _h.UserAsync(Ct);
        await _h.AssignAsync(designer, await _h.RoleAsync(Ct, ["hrm.form_definitions.design", "hrm.form_responses.respond"], [("*", "all")], []), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(designer, detail, Ct)).Status);
        Assert.Contains(Secret, (await _h.GetAsync(l.Org.Approver, detail, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_id = $1 and actor_user_id = $2", Ct, response, l.Org.Approver));

        // The person's own privacy copy says that a form was sent and withholds what was in it (coordinator's ruling, R-1742); a test copy of the database empties every form's answers.
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, l.Employment);
        var section = await InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(x => x.ModuleCode == "hrm")
            .ExportAsync(new PersonalDataSubject(person, [l.Employment], [l.User], l.Org.Hr), Ct));
        var copied = section.Tables.Single(x => x.Table == "hrm.form_responses");
        Assert.Equal((1, true), (copied.Rows.Count, copied.Withheld.ContainsKey("exit_answers")));
        Assert.DoesNotContain("TEST-EXIT-ANSWER", string.Concat(section.Tables.SelectMany(x => x.Rows).Select(r => r.ToJsonString())), StringComparison.Ordinal);
        using var masking = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(ContractNode.RepositoryRoot(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/masking-profile.json"), Ct));
        Assert.Equal("json", masking.RootElement.GetProperty("tables").GetProperty("hrm.form_responses").GetProperty("columns").GetProperty("answers").GetProperty("strategy").GetString());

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
