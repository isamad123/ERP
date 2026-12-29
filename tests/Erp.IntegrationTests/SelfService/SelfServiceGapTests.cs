#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;


namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The self-service gaps of part G14 (CR-255) through the real API, access engine, approval engine, attachment service and PostgreSQL, with the shipped roles: proof files on a change
/// of personal data (WSP-20), files on HR requests and helpdesk tickets (MOB-101), a sent-back change corrected and sent again (SSP-12, MOB-62), draft polls and surveys corrected and
/// deleted (ERL-06), birthdays of one's own team and unit (SSP-02) and the Hijri date switch (SSP-08).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class SelfServiceGapTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Me = "/api/hrm/me";
    private const string Attachments = "/api/doc/attachments";
    private const string Engagement = "/api/hrm/engagement";
    private const string Desk = "/api/hrm/helpdesk";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "gap");
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static byte[] Pdf(string text) => System.Text.Encoding.UTF8.GetBytes("%PDF-1.7\n" + text + "\n%%EOF\n");

    private async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsync(Guid user, string ownerType, Guid owner, string name = "proof.pdf")
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(ownerType), "OwnerType" }, { new StringContent(owner.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(Pdf(name));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", name);
        using var response = await client.PostAsync(new Uri(Attachments, UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static bool Stored(HttpStatusCode status) => status is HttpStatusCode.Created or HttpStatusCode.OK;

    private async Task<HttpStatusCode> ListStatusAsync(Guid user, string ownerType, Guid owner) => (await _h.GetAsync(user, $"{Attachments}?ownerType={ownerType}&ownerId={owner}", Ct)).Status;

    private async Task<Guid> TaskOfAsync(Guid instance) =>
        await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at desc limit 1", Ct, instance);

    private static object Address(string street) => new { kind = "address", proposed = new { kind = "current", address = new { line1 = street, city = "Lahore" } } };

    [Fact]
    [Trait("Requirement", "FR-HRM-WSP-20")]
    public async Task G14_FR_HRM_WSP_20_a_proof_on_a_change_shows_in_HRs_queue_and_is_read_only_by_the_parties_and_HR()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var (_, colleague) = await o.HireAsync("employee");
        var asked = await _h.PostAsync(user, $"{Me}/change-requests", Address("1 Canal Road"), Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();

        async Task<string> ProofAsync() => (await _h.GetAsync(o.Approver, "/api/hrm/workspaces/hr", Ct)).Json.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("source").GetString() == "change_requests" && i.GetProperty("id").GetString() == id.ToString()).GetProperty("detail").GetString()!;

        Assert.Equal("proof_missing", await ProofAsync());
        var up = await UploadAsync(user, "hrm.change_requests", id);
        Assert.True(Stored(up.Status), up.Body.ToString());
        Assert.Equal("proof_attached", await ProofAsync());

        // HR reads it (and it is sensitive); a colleague finds nothing and cannot add.
        var file = up.Body.GetProperty("id").GetGuid();
        Assert.True(up.Body.GetProperty("isSensitive").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(o.Approver, $"{Attachments}/{file}/content", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(colleague, "hrm.change_requests", id));
        Assert.False(Stored((await UploadAsync(colleague, "hrm.change_requests", id)).Status));

        // After the decision the files are named on the request and nothing more is added.
        var task = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.change_requests where id = $1 and file_ids = array[$2]::uuid[]", Ct, id, file));
        Assert.False(Stored((await UploadAsync(user, "hrm.change_requests", id, "late.pdf")).Status));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-12")]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G14_FR_HRM_SSP_12_a_sent_back_change_is_corrected_by_the_person_who_asked_and_goes_to_HR_again()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var (_, colleague) = await o.HireAsync("employee");
        var asked = await _h.PostAsync(user, $"{Me}/change-requests", Address("1 Wrong Road"), Ct);
        var id = asked.Json.GetProperty("id").GetGuid();
        var instance = asked.Json.GetProperty("instanceId").GetGuid();
        var version = asked.Json.GetProperty("rowVersion").GetInt64();
        var corrected = new { proposed = new { kind = "current", address = new { line1 = "2 Right Road", city = "Lahore" } }, rowVersion = version + 1 };

        // Nothing to correct while it waits.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(user, $"{Me}/change-requests/{id}", new { corrected.proposed, rowVersion = version }, Ct)).Status);

        var task = await TaskOfAsync(instance);
        var back = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/return", new { comment = "the street is wrong" }, Ct);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>(
            "select count(*) from wf.outbox_messages where event_type = 'kernel.workflow.instance_returned' and aggregate_id = $1 and payload->>'link' = '/me/requests'", Ct, instance));
        var listed = (await _h.GetAsync(user, $"{Me}/change-requests", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        Assert.True(listed.GetProperty("canResend").GetBoolean());
        Assert.Equal("the street is wrong", listed.GetProperty("returnReason").GetString());
        corrected = corrected with { rowVersion = listed.GetProperty("rowVersion").GetInt64() };

        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(colleague, $"{Me}/change-requests/{id}", corrected, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(user, $"{Me}/change-requests/{id}", corrected with { rowVersion = 1 }, Ct)).Status);
        var sent = await _h.PutAsync(user, $"{Me}/change-requests/{id}", corrected, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);

        var again = await TaskOfAsync(instance);
        Assert.NotEqual(task, again);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{again}/approve", new { comment = "ok" }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.change_requests where id = $1 and status = 'applied' and proposed->'address'->>'line1' = '2 Right Road'", Ct, id));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-101")]
    public async Task G14_FR_HRM_MOB_101_an_HR_request_and_a_helpdesk_ticket_take_files_that_only_their_two_sides_see()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var (_, colleague) = await o.HireAsync("employee");
        var made = await _h.PostAsync(user, $"{Me}/service-requests", new { kind = "other", note = "see the paper" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var request = made.Json.GetProperty("id").GetGuid();
        Assert.True(Stored((await UploadAsync(user, "hrm.service_requests", request)).Status));
        Assert.True(Stored((await UploadAsync(o.Approver, "hrm.service_requests", request, "answer.pdf")).Status)); // HR handles it
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(o.Approver, "hrm.service_requests", request));
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(colleague, "hrm.service_requests", request));
        Assert.False(Stored((await UploadAsync(colleague, "hrm.service_requests", request)).Status));
        var row = await _h.ScalarAsync<long>("select row_version from hrm.service_requests where id = $1", Ct, request);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/hrm/service-requests/{request}/status", new { status = "fulfilled", rowVersion = row }, Ct)).Status);
        Assert.False(Stored((await UploadAsync(user, "hrm.service_requests", request, "late.pdf")).Status));
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(user, "hrm.service_requests", request)); // still read

        var (_, agent) = await o.HireAsync("employee");
        await _h.AssignAsync(agent, await _h.RoleAsync(Ct, ["hrm.helpdesk.agent", "hrm.helpdesk.read_own"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var hr = o.Approver;
        var queue = await _h.PostAsync(hr, $"{Desk}/queues", new { companyId = o.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Queries", ur = "سوالات" } }, Ct);
        var queueId = queue.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"{Desk}/queues/{queueId}/members/{agent}", new { }, Ct)).Status);
        var category = await _h.PostAsync(hr, $"{Desk}/categories", new
        {
            companyId = o.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payslip", ur = "پے سلپ" }, queueId, responseHours = 8, resolutionHours = 48, hoursBasis = "calendar", routing = Array.Empty<object>(),
        }, Ct);
        var raised = await _h.PostAsync(user, $"{Desk}/tickets", new { categoryId = category.Json.GetProperty("id").GetGuid(), subject = "My payslip", body = "Please check the file." }, Ct);
        Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
        var ticket = raised.Json.GetProperty("id").GetGuid();
        Assert.True(Stored((await UploadAsync(user, "hrm.helpdesk_tickets", ticket)).Status));
        Assert.True(Stored((await UploadAsync(agent, "hrm.helpdesk_tickets", ticket, "reply.pdf")).Status));
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(colleague, "hrm.helpdesk_tickets", ticket));
        Assert.False(Stored((await UploadAsync(colleague, "hrm.helpdesk_tickets", ticket)).Status));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-06")]
    public async Task G14_FR_HRM_ERL_06_a_draft_poll_or_survey_is_corrected_and_deleted_an_opened_one_is_not()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, employee) = await o.HireAsync("employee");
        var hr = o.Approver;
        var later = ReportOrg.Iso(o.Today.AddDays(30));
        var two = new[] { new { code = "a", text = "A" }, new { code = "b", text = "B" } };
        var poll = (await _h.PostAsync(hr, $"{Engagement}/polls", new { companyId = o.Company, question = "Teh canteen?", options = two, audienceRule = new { }, closesOn = later }, Ct)).Json;
        var id = poll.GetProperty("id").GetGuid();
        var edit = new { question = "The canteen?", options = two, audienceRule = new { }, closesOn = later, rowVersion = poll.GetProperty("rowVersion").GetInt64() };

        Assert.NotEqual(HttpStatusCode.OK, (await _h.PutAsync(employee, $"{Engagement}/polls/{id}", edit, Ct)).Status);
        var changed = await _h.PutAsync(hr, $"{Engagement}/polls/{id}", edit, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal("The canteen?", changed.Json.GetProperty("question").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(hr, $"{Engagement}/polls/{id}", edit, Ct)).Status); // the version seen is old now
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Engagement}/polls/{id}/open?rowVersion=1", new { }, Ct)).Status); // published only as the publisher saw it (R-3753)
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Engagement}/polls/{id}/open", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Engagement}/polls/{id}/open?rowVersion={changed.Json.GetProperty("rowVersion").GetInt64()}", new { }, Ct)).Status);
        var opened = await _h.ScalarAsync<long>("select row_version from hrm.polls where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(hr, $"{Engagement}/polls/{id}", new { edit.question, edit.options, edit.audienceRule, edit.closesOn, rowVersion = opened }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.DeleteAsync(hr, $"{Engagement}/polls/{id}?rowVersion={opened}", Ct)).Status);

        var survey = (await _h.PostAsync(hr, $"{Engagement}/surveys", new
        {
            companyId = o.Company, kind = "pulse", title = "Pulse", segmentRule = new { }, opensOn = ReportOrg.Iso(o.Today), closesOn = later, questions = new[] { new { code = "q1", text = "How are you?", type = "rating" } },
        }, Ct)).Json;
        var surveyId = survey.GetProperty("id").GetGuid();
        var surveyChange = await _h.PutAsync(hr, $"{Engagement}/surveys/{surveyId}", new
        {
            kind = "pulse", title = "Pulse, corrected", segmentRule = new { }, opensOn = ReportOrg.Iso(o.Today), closesOn = later,
            questions = new[] { new { code = "q1", text = "How are you today?", type = "rating" } }, rowVersion = survey.GetProperty("rowVersion").GetInt64(),
        }, Ct);
        Assert.True(surveyChange.Status == HttpStatusCode.OK, surveyChange.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.DeleteAsync(hr, $"{Engagement}/surveys/{surveyId}?rowVersion={surveyChange.Json.GetProperty("rowVersion").GetInt64()}", Ct)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.surveys where id = $1", Ct, surveyId));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-02")]
    public async Task G14_FR_HRM_SSP_02_birthdays_of_ones_own_team_and_unit_show_day_and_month_only_and_a_company_switches_them_off()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (mate, mateUser) = await o.HireAsync("employee", manager);
        var (_, other) = await o.HireAsync("employee", place: await _h.PlaceAsync(o.Company, Ct));
        var born = o.Today.AddDays(3).AddYears(-30);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = (select person_id from hrm.employments where id = $2)", Ct, born, mate);

        var mine = await _h.GetAsync(managerUser, $"{Me}/birthdays", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var row = mine.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetGuid() == mate);
        Assert.Equal(born.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture), row.GetProperty("monthDay").GetString());
        Assert.DoesNotContain(born.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("dateOfBirth", mine.Body, StringComparison.OrdinalIgnoreCase);

        // Never one's own, and never someone of another team and unit.
        Assert.DoesNotContain(mate.ToString(), (await _h.GetAsync(mateUser, $"{Me}/birthdays", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(mate.ToString(), (await _h.GetAsync(other, $"{Me}/birthdays", Ct)).Body, StringComparison.Ordinal);

        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.ssp.birthdays_enabled", new { layer = "company", scopeId = o.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var none = (await _h.GetAsync(managerUser, $"{Me}/birthdays", Ct)).Json;
        Assert.False(none.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-08")]
    public async Task G14_FR_HRM_SSP_08_a_person_switches_Hijri_dates_on_for_themselves_only()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var (_, colleague) = await o.HireAsync("employee");
        var before = (await _h.GetAsync(user, $"{Me}/date-display", Ct)).Json;
        Assert.False(before.GetProperty("hijri").GetBoolean());
        var set = await _h.PutAsync(user, "/api/cfg/me/settings/hrm.ssp.hijri_dates", new { value = true }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var after = (await _h.GetAsync(user, $"{Me}/date-display", Ct)).Json;
        Assert.True(after.GetProperty("hijri").GetBoolean());
        Assert.Equal("umm_al_qura", after.GetProperty("method").GetString());
        Assert.False((await _h.GetAsync(colleague, $"{Me}/date-display", Ct)).Json.GetProperty("hijri").GetBoolean());
    }
}
