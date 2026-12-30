#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Net.Http.Headers;
using Erp.Hrm.Application.Privacy;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.Extensions.DependencyInjection;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.SelfService;

/// <summary>The access rules of part G14, one case per rule the review found unprotected (R-3750 to R-3759).</summary>
public sealed partial class SelfServiceGapTests
{
    private async Task<HttpStatusCode> DeleteFileAsync(Guid user, Guid file) => (await _h.DeleteAsync(user, $"{Attachments}/{file}", Ct)).Status;

    private async Task<Guid> FileAsync(Guid user, string ownerType, Guid owner, string name)
    {
        var up = await UploadAsync(user, ownerType, owner, name);
        Assert.True(Stored(up.Status), up.Body.ToString());
        return up.Body.GetProperty("id").GetGuid();
    }

    private async Task<HttpStatusCode> ReplaceAsync(Guid user, string ownerType, Guid owner, Guid file)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(ownerType), "OwnerType" }, { new StringContent(owner.ToString()), "OwnerId" }, { new StringContent(file.ToString()), "ReplacesFileId" } };
        var content = new ByteArrayContent(Pdf("other"));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(content, "File", "other.pdf");
        using var response = await client.PostAsync(new Uri(Attachments, UriKind.Relative), form, Ct);
        return response.StatusCode;
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-WSP-20")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G14_R3750_R3756_R3758_who_asked_for_somebody_counts_only_while_they_still_could_and_nobody_removes_the_other_sides_paper()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (boss, manager) = await o.HireAsync("line_manager");
        var (report, user) = await o.HireAsync("employee", boss);
        var asked = await _h.PostAsync(manager, $"/api/hrm/team/{report}/change-requests", new { kind = "address", proposed = new { kind = "current", address = new { line1 = "1 Team Road", city = "Lahore" } } }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        var instance = asked.Json.GetProperty("instanceId").GetGuid();

        var theirs = await FileAsync(user, "hrm.change_requests", id, "mine.pdf");
        var managers = await FileAsync(manager, "hrm.change_requests", id, "managers.pdf");
        Assert.Equal(HttpStatusCode.Forbidden, await DeleteFileAsync(manager, theirs));
        Assert.Equal(HttpStatusCode.Forbidden, await DeleteFileAsync(user, managers));
        Assert.Equal(HttpStatusCode.Forbidden, await ReplaceAsync(manager, "hrm.change_requests", id, theirs));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(manager, $"{Attachments}/{theirs}/restore", new { }, Ct)).Status);

        // Sent back: the manager's own page does not list it, so the notice leads to their sent requests; the person it is about may not correct it.
        var task = await TaskOfAsync(instance);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/return", new { comment = "street" }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>(
            "select count(*) from wf.outbox_messages where event_type = 'kernel.workflow.instance_returned' and aggregate_id = $1 and payload->>'link' = $2", Ct, instance, $"/sent-requests/{instance}"));
        var row = await _h.ScalarAsync<long>("select row_version from hrm.change_requests where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(user, $"{Me}/change-requests/{id}", new { proposed = new { kind = "current", address = new { line1 = "2 Road", city = "Lahore" } }, rowVersion = row }, Ct)).Status);

        // The manager loses the role while it still waits: nothing of the person's is theirs any more.
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(manager, "hrm.change_requests", id));
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1 and role_id = (select id from iam.roles where code = 'line_manager')", Ct, manager);
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(manager, "hrm.change_requests", id));
        Assert.False(Stored((await UploadAsync(manager, "hrm.change_requests", id)).Status));
        Assert.Equal(HttpStatusCode.NotFound, await DeleteFileAsync(manager, managers));
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(user, "hrm.change_requests", id));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteFileAsync(user, theirs)); // one's own goes
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-WSP-20")]
    public async Task G14_R3751_whoever_the_request_waits_for_reads_the_proof_also_as_a_deputy()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var (_, deputy) = await o.HireAsync("employee");
        var asked = await _h.PostAsync(user, $"{Me}/change-requests", Address("3 Deputy Road"), Ct);
        var id = asked.Json.GetProperty("id").GetGuid();
        var file = await FileAsync(user, "hrm.change_requests", id, "proof.pdf");
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(deputy, "hrm.change_requests", id));

        await _h.AssignAsync(o.Approver, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'employee'", Ct), null, _h.Today.AddDays(-1), null, Ct); // hands work over like anybody
        // As under a company's route that names a person: the step waits for that person, who hands their work to a deputy.
        await _h.ExecAsync("update wf.workflow_tasks set assignee_user_id = $1, assignee_role_id = null where instance_id = $2 and status = 'pending'", Ct, o.Approver, asked.Json.GetProperty("instanceId").GetGuid());
        var today = ReportOrg.Iso(o.Today);
        var delegated = await _h.PostAsync(o.Approver, "/api/iam/me/delegations", new { toUserId = deputy, from = today, to = ReportOrg.Iso(o.Today.AddDays(5)), reason = "leave" }, Ct);
        Assert.True(delegated.Status == HttpStatusCode.Created, delegated.Body);
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(deputy, "hrm.change_requests", id));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(deputy, $"{Attachments}/{file}/content", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task G14_R3757_a_kind_the_company_has_closed_since_is_closed_for_a_second_sending_too()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var asked = await _h.PostAsync(user, $"{Me}/change-requests", Address("4 Closed Road"), Ct);
        var id = asked.Json.GetProperty("id").GetGuid();
        var task = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/return", new { comment = "again" }, Ct)).Status);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var closed = await _h.PutAsync(admin, "/api/cfg/settings/hrm.ssp.changeable_fields", new { layer = "company", scopeId = o.Company, value = new[] { "contact:direct" }, reason = "test" }, Ct);
        Assert.True(closed.Status == HttpStatusCode.Accepted, closed.Body); // the company's setting waits for a second administrator
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var agreed = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{closed.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
        var row = await _h.ScalarAsync<long>("select row_version from hrm.change_requests where id = $1", Ct, id);
        var again = await _h.PutAsync(user, $"{Me}/change-requests/{id}", new { proposed = new { kind = "current", address = new { line1 = "5 Road", city = "Lahore" } }, rowVersion = row }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, again.Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-101")]
    public async Task G14_R3755_R3756_R3759_a_paper_HR_adds_asks_the_phone_what_a_payslip_asks_and_only_its_author_removes_it()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var made = await _h.PostAsync(user, $"{Me}/service-requests", new { kind = "other", note = "see" }, Ct);
        var request = made.Json.GetProperty("id").GetGuid();
        var mine = await FileAsync(user, "hrm.service_requests", request, "mine.pdf");
        await fx.SetClaimAsync(_h.Code, "addons", new System.Text.Json.Nodes.JsonArray("mobile.apps"), Ct);
        var phone = await _h.PhoneAsync(user, Ct);
        await _h.ExecAsync("update iam.devices set trust_state = 'pending' where id = $1", Ct, phone.Device);
        var list = $"{Attachments}?ownerType=hrm.service_requests&ownerId={request}";
        var own = await phone.GetAsync(list);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body); // one's own papers from any phone

        var answer = await FileAsync(o.Approver, "hrm.service_requests", request, "payslip.pdf");
        var refused = await phone.GetAsync(list);
        Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("not_trusted", StringComparison.Ordinal), refused.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync($"{Attachments}/{answer}/content")).Status);
        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(user, "hrm.service_requests", request)); // the web asks nothing more
        Assert.Equal(HttpStatusCode.Forbidden, await DeleteFileAsync(user, answer));
        Assert.Equal(HttpStatusCode.Forbidden, await DeleteFileAsync(o.Approver, mine));
        Assert.Equal(HttpStatusCode.Forbidden, await ReplaceAsync(user, "hrm.service_requests", request, answer));

        // HR of another company handles nothing of this one's.
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var elsewhere = await _h.UserAsync(Ct, null, "employee");
        var hrRole = await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct);
        await _h.AssignAsync(elsewhere, hrRole, other.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(elsewhere, "hrm.service_requests", request));
        Assert.False(Stored((await UploadAsync(elsewhere, "hrm.service_requests", request)).Status));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-WSP-20")]
    public async Task G14_R3759_a_role_whose_field_rules_hide_personal_data_reads_no_proof()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync("employee");
        var asked = await _h.PostAsync(user, $"{Me}/change-requests", Address("6 Masked Road"), Ct);
        var id = asked.Json.GetProperty("id").GetGuid();
        await FileAsync(user, "hrm.change_requests", id, "proof.pdf");
        async Task<Guid> ReaderAsync(string access)
        {
            var reader = await _h.UserAsync(Ct, null, "employee");
            var role = await _h.RoleAsync(Ct, ["hrm.change_requests.read"], [("*", "all")], [("hrm.change_requests", "class:personal", access)]);
            await _h.AssignAsync(reader, role, null, _h.Today.AddDays(-1), null, Ct);
            return reader;
        }

        Assert.Equal(HttpStatusCode.OK, await ListStatusAsync(await ReaderAsync("read_only"), "hrm.change_requests", id));
        Assert.Equal(HttpStatusCode.NotFound, await ListStatusAsync(await ReaderAsync("hidden"), "hrm.change_requests", id));
    }

    private async Task<(Guid Requester, Guid Agent, Guid Ticket, Func<Task<Guid>> Raise)> TicketAsync(ReportOrg o)
    {
        var (_, user) = await o.HireAsync("employee");
        var (_, agent) = await o.HireAsync("employee");
        await _h.AssignAsync(agent, await _h.RoleAsync(Ct, ["hrm.helpdesk.agent", "hrm.helpdesk.read_own"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var queue = await _h.PostAsync(o.Approver, $"{Desk}/queues", new { companyId = o.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Queries", ur = "سوالات" } }, Ct);
        var queueId = queue.Json.GetProperty("id").GetGuid();
        await _h.PostAsync(o.Approver, $"{Desk}/queues/{queueId}/members/{agent}", new { }, Ct);
        var category = await _h.PostAsync(o.Approver, $"{Desk}/categories", new
        {
            companyId = o.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Pay", ur = "تنخواہ" }, queueId, responseHours = 8, resolutionHours = 48, hoursBasis = "calendar", routing = Array.Empty<object>(),
        }, Ct);
        var categoryId = category.Json.GetProperty("id").GetGuid();
        async Task<Guid> Raise()
        {
            var raised = await _h.PostAsync(user, $"{Desk}/tickets", new { categoryId, subject = "A question", body = "See the file." }, Ct);
            Assert.True(raised.Status == HttpStatusCode.Created, raised.Body);
            return raised.Json.GetProperty("id").GetGuid();
        }

        return (user, agent, await Raise(), Raise);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-101")]
    public async Task G14_R3759_a_tickets_files_are_sensitive_and_a_merged_ticket_takes_none()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var t = await TicketAsync(o);
        var up = await UploadAsync(t.Requester, "hrm.helpdesk_tickets", t.Ticket);
        Assert.True(up.Body.GetProperty("isSensitive").GetBoolean());
        var file = up.Body.GetProperty("id").GetGuid();
        var second = await t.Raise();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(t.Agent, $"{Desk}/tickets/{second}/merge", new { intoId = t.Ticket }, Ct)).Status);
        Assert.False(Stored((await UploadAsync(t.Requester, "hrm.helpdesk_tickets", second)).Status));
        Assert.False(Stored((await UploadAsync(t.Agent, "hrm.helpdesk_tickets", second)).Status));
        Assert.Equal(HttpStatusCode.Forbidden, await DeleteFileAsync(t.Agent, file));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteFileAsync(t.Requester, file));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PRV-04")]
    public async Task G14_R3759_an_erasure_takes_every_file_of_the_person_also_a_removed_one_and_leaves_a_held_one()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var t = await TicketAsync(o);
        var employment = await _h.ScalarAsync<Guid>("select requester_employment_id from hrm.helpdesk_tickets where id = $1", Ct, t.Ticket);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        var made = await _h.PostAsync(t.Requester, $"{Me}/service-requests", new { kind = "other", note = "see" }, Ct);
        var request = made.Json.GetProperty("id").GetGuid();
        var changed = await _h.PostAsync(t.Requester, $"{Me}/change-requests", Address("7 Erased Road"), Ct);
        var change = changed.Json.GetProperty("id").GetGuid();

        var onTicket = await FileAsync(t.Requester, "hrm.helpdesk_tickets", t.Ticket, "ticket.pdf");
        var onRequest = await FileAsync(t.Requester, "hrm.service_requests", request, "request.pdf");
        var onChange = await FileAsync(t.Requester, "hrm.change_requests", change, "change.pdf");
        var removed = await FileAsync(t.Requester, "hrm.change_requests", change, "removed.pdf");
        var held = await FileAsync(t.Requester, "hrm.service_requests", request, "held.pdf");
        Assert.Equal(HttpStatusCode.NoContent, await DeleteFileAsync(t.Requester, removed));
        await _h.ExecAsync("update doc.files set legal_hold = true, legal_hold_reason = 'TEST dispute' where id = $1", Ct, held);

        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using (var scope = _h.App.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
            var hrm = scope.ServiceProvider.GetServices<IPersonalDataSource>().Single(s => s.GetType().Name == "HrmPersonalData");
            await hrm.EraseAsync(new PersonalDataSubject(person, [employment], [t.Requester], o.Approver), ["requests", PrivacyRules.Identity], "TEST erasure", Ct);
        }

        foreach (var file in new[] { onTicket, onRequest, onChange, removed })
        {
            Assert.Equal(FileStatuses.PurgedKey, await _h.ScalarAsync<string>("select storage_key from doc.files where id = $1", Ct, file));
        }

        Assert.NotEqual(FileStatuses.PurgedKey, await _h.ScalarAsync<string>("select storage_key from doc.files where id = $1", Ct, held));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-02")]
    public async Task G14_R3759_the_birthday_list_shows_neither_another_company_nor_a_leaver_and_each_look_is_logged()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (boss, manager) = await o.HireAsync("line_manager");
        var (mate, _) = await o.HireAsync("employee", boss);
        var (left, _) = await o.HireAsync("employee", boss);
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (abroad, _) = await other.HireAsync("employee");
        var born = o.Today.AddDays(2).AddYears(-30);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id in (select person_id from hrm.employments where id = any($2))", Ct, born, new[] { mate, left, abroad });
        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, left);
        const string Looks = "select count(*) from aud.access_log where actor_user_id = $1 and 'date_of_birth' = any(fields)";
        var before = await _h.ScalarAsync<long>(Looks, Ct, manager);

        var shown = (await _h.GetAsync(manager, $"{Me}/birthdays", Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToList();

        Assert.Equal([mate], shown);
        Assert.Equal(before + 1, await _h.ScalarAsync<long>(Looks, Ct, manager));
    }
}
