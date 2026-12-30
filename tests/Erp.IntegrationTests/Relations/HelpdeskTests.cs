using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
#pragma warning disable CA1861 // literal test data arrays, each used once

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// The HR helpdesk and the knowledge base through the real API, access engine and PostgreSQL (slice S1.72c Build items 14 and 15; FR-HRM-ERL-05, -08, WSP-17): the setup, a
/// request and its whole life (answer, internal note, reply, resolution, rating), who sees a ticket ("not found" for everybody else), merge and link, the report's exact
/// figures, the deadline job that only announces, and the knowledge base with its audience, versions, votes and suggestions.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HelpdeskTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/hrm/helpdesk";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "hlp");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Desk(ReportOrg Org, Guid HrAdmin, Guid Agent, Guid OtherAgent, Guid Requester, Guid RequesterEmployment, Guid Stranger, Guid Queue, Guid Category);

    private async Task<Desk> DeskAsync(int responseHours = 8, int resolutionHours = 48, string basis = "calendar")
    {
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var agentRole = await _h.RoleAsync(Ct, ["hrm.helpdesk.agent", "hrm.helpdesk.read_own"], [("*", "all")]);
        var (_, agent) = await org.HireAsync("employee");
        var (_, other) = await org.HireAsync("employee");
        await _h.AssignAsync(agent, agentRole, null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(other, agentRole, null, _h.Today.AddDays(-1), null, Ct);
        var (employment, requester) = await org.HireAsync("employee");
        var (_, stranger) = await org.HireAsync("employee");
        var hr = org.Approver;
        var queue = await CreatedAsync(hr, "/queues", new { companyId = org.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payroll queries", ur = "پے رول سوالات" } });
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"{Base}/queues/{queue}/members/{agent}", new { }, Ct)).Status);
        var category = await CreatedAsync(hr, "/categories", new
        {
            companyId = org.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payslip", ur = "پے سلپ" }, queueId = queue,
            responseHours, resolutionHours, hoursBasis = basis, routing = Array.Empty<object>(),
        });
        return new Desk(org, hr, agent, other, requester, employment, stranger, queue, category);
    }

    private async Task<Guid> CreatedAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, Base + path, body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> RaiseAsync(Desk d, string subject = "My payslip shows the wrong month", string body = "Please check the March payslip, the month is wrong.")
    {
        var made = await _h.PostAsync(d.Requester, $"{Base}/tickets", new { categoryId = d.Category, subject, body }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task R2602_FR_KRN_IAM_12_the_HR_administrator_of_another_company_works_no_ticket_here()
    {
        var d = await DeskAsync();
        var id = await RaiseAsync(d);
        var article = await CreatedAsync(d.HrAdmin, "/kb", new { companyId = d.Org.Company, code = "k" + Guid.NewGuid().ToString("N")[..8], language = "en", title = "Payslips", body = "<p>How to read one</p>" });
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.RoleIdAsync("hr_admin", Ct), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        foreach (var (path, body) in new (string, object)[]
        {
            ("/queues", new { companyId = d.Org.Company, code = "x1", name = new { en = "X", ur = "X" } }), ($"/queues/{d.Queue}/members/{d.OtherAgent}", new { }), ($"/categories/{d.Category}/retire", new { }),
            ($"/tickets/{id}/assign", new { }), ($"/tickets/{id}/messages", new { body = "hello" }), ($"/tickets/{id}/status", new { status = "resolved" }), ($"/kb/{article}/publish", new { }), ($"/kb/{article}/retire", new { }),
        })
        {
            var answer = await _h.PostAsync(other, Base + path, body, Ct);
            Assert.True(answer.Status == HttpStatusCode.NotFound, $"{path}: {answer.Status} {answer.Body}");
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Base}/tickets/{id}", Ct)).Status);
        Assert.DoesNotContain(id.ToString("D"), (await _h.GetAsync(other, $"{Base}/queue-tickets", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(d.Queue.ToString("D"), (await _h.GetAsync(other, $"{Base}/queues", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Base}/report?companyId={d.Org.Company}", Ct)).Status);
        Assert.Contains(id.ToString("D"), (await _h.GetAsync(d.HrAdmin, $"{Base}/queue-tickets", Ct)).Body, StringComparison.Ordinal); // the company's own HR sees it
        const string Workspace = "/api/hrm/workspaces/hr?source=helpdesk&pageSize=50"; // the HR workspace follows the helpdesk's rule (R-2670)
        Assert.DoesNotContain(id.ToString("D"), (await _h.GetAsync(other, Workspace, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(0, (await _h.GetAsync(other, Workspace, Ct)).Json.GetProperty("total").GetInt32());
        Assert.True((await _h.GetAsync(d.HrAdmin, Workspace, Ct)).Json.GetProperty("total").GetInt32() > 0);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.HrAdmin, $"{Base}/kb/{article}/publish", new { }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_a_request_goes_to_its_queue_and_its_messages_are_sealed()
    {
        var d = await DeskAsync();
        var id = await RaiseAsync(d);
        Assert.StartsWith("HD-", await _h.ScalarAsync<string>("select ticket_no from hrm.helpdesk_tickets where id = $1", Ct, id), StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.helpdesk_messages where ticket_id = $1 and position(convert_to('payslip', 'UTF8') in body) > 0", id));
        Assert.True(await _h.ScalarAsync<bool>("select resolution_due_at = opened_at + interval '48 hours' and response_due_at = opened_at + interval '8 hours' from hrm.helpdesk_tickets where id = $1", Ct, id));

        // The agents of the queue see it in their queue, with the neutral notice raised for them (number and link, never the subject).
        var queue = await _h.GetAsync(d.Agent, $"{Base}/queue-tickets", Ct);
        Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
        Assert.Contains(id.ToString("D"), queue.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.helpdesk.new_ticket' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, d.Agent));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and payload::text like '%payslip%'", id));

        // The requester reads their own ticket; an agent of another queue, a stranger and the requester's colleagues get "not found".
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(d.Requester, $"{Base}/tickets/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(d.Agent, $"{Base}/tickets/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(d.HrAdmin, $"{Base}/tickets/{id}", Ct)).Status); // the helpdesk manager sees every ticket
        foreach (var outsider in new[] { d.OtherAgent, d.Stranger })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, $"{Base}/tickets/{id}", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(outsider, $"{Base}/tickets/{id}/messages", new { body = "hello" }, Ct)).Status);
        }

        Assert.DoesNotContain(id.ToString("D"), (await _h.GetAsync(d.OtherAgent, $"{Base}/queue-tickets", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_an_answer_a_private_note_a_reply_a_resolution_and_a_rating_follow_the_rules()
    {
        var d = await DeskAsync();
        var id = await RaiseAsync(d);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/assign", new { }, Ct)).Status);

        // An internal note is the agents'; it is not a first response and the requester never reads it.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/messages", new { body = "Check the March run before answering", @internal = true }, Ct)).Status);
        Assert.True(await _h.ScalarAsync<bool>("select first_response_at is null from hrm.helpdesk_tickets where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/messages", new { body = "sneaky", @internal = true }, Ct)).Status);

        // The answer is the first response; the ticket now waits for the requester and they are told.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/messages", new { body = "The month was corrected." }, Ct)).Status);
        Assert.Equal("pending_requester", await _h.ScalarAsync<string>("select status from hrm.helpdesk_tickets where id = $1", Ct, id));
        Assert.True(await _h.ScalarAsync<bool>("select first_response_at is not null from hrm.helpdesk_tickets where id = $1", Ct, id));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.helpdesk.updated' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, d.Requester));
        var seen = await _h.GetAsync(d.Requester, $"{Base}/tickets/{id}", Ct);
        Assert.Contains("The month was corrected.", seen.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Check the March run", seen.Body, StringComparison.Ordinal);
        Assert.Contains("Check the March run", (await _h.GetAsync(d.Agent, $"{Base}/tickets/{id}", Ct)).Body, StringComparison.Ordinal);

        // The requester's reply reopens it; the agents are told. Rating before resolution is refused.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/messages", new { body = "Thank you, still one more question." }, Ct)).Status);
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.helpdesk_tickets where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/rating", new { score = 5 }, Ct)).Status);

        // Resolving is the agents'; an impossible move is refused; the requester's rating closes it, once.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/status", new { status = "resolved" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/status", new { status = "closed" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/status", new { status = "resolved" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/rating", new { score = 9 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/rating", new { score = 4, comment = "Quick and clear" }, Ct)).Status);
        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.helpdesk_tickets where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/rating", new { score = 5 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Requester, $"{Base}/tickets/{id}/messages", new { body = "late" }, Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.helpdesk_ratings where position(convert_to('Quick', 'UTF8') in comment) > 0"));

        // A message is never changed or removed: the database refuses it.
        var update = await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.helpdesk_messages set kind = 'agent' where ticket_id = $1", Ct, id));
        Assert.Contains("append", update.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>X2 (R-3479): on a request of their own an agent and the HR administrator are the requester: they read what the requester reads and write no internal note; the others work on it as always.</summary>
    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task X2_R3479_FR_HRM_ERL_05_nobody_reads_or_writes_an_internal_note_on_their_own_request()
    {
        var d = await DeskAsync();
        var (_, second) = await d.Org.HireAsync("employee");
        await _h.AssignAsync(second, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        foreach (var (requester, colleague) in new[] { (d.Agent, d.HrAdmin), (second, d.Agent) })
        {
            var made = await _h.PostAsync(requester, $"{Base}/tickets", new { categoryId = d.Category, subject = "My own pay", body = "Please look at my own payslip." }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var id = made.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(colleague, $"{Base}/tickets/{id}/messages", new { body = "A word among us", @internal = true }, Ct)).Status);
            var own = await _h.GetAsync(requester, $"{Base}/tickets/{id}", Ct);
            Assert.True(own.Status == HttpStatusCode.OK, own.Body);
            Assert.DoesNotContain("A word among us", own.Body, StringComparison.Ordinal);
            Assert.False(own.Json.GetProperty("internalNotes").GetBoolean());
            Assert.Equal(1, own.Json.GetProperty("messages").GetArrayLength());
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(requester, $"{Base}/tickets/{id}/messages", new { body = "mine", @internal = true }, Ct)).Status);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(requester, $"{Base}/tickets/{id}/messages", new { body = "One more thing." }, Ct)).Status);
            Assert.True(await _h.ScalarAsync<bool>("select first_response_at is null from hrm.helpdesk_tickets where id = $1", Ct, id)); // one's own message is no first answer
            var theirs = await _h.GetAsync(colleague, $"{Base}/tickets/{id}", Ct);
            Assert.Contains("A word among us", theirs.Body, StringComparison.Ordinal);
            Assert.True(theirs.Json.GetProperty("internalNotes").GetBoolean());
        }
    }

    /// <summary>X2 (R-3479, R-3779): the same holds when the person asked with another user of theirs.</summary>
    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task X2_R3479_FR_HRM_ERL_05_a_request_made_with_another_user_of_the_same_person_is_ones_own()
    {
        var d = await DeskAsync();
        var id = await RaiseAsync(d);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.HrAdmin, $"{Base}/tickets/{id}/messages", new { body = "A word among us", @internal = true }, Ct)).Status);
        Assert.Contains("A word among us", (await _h.GetAsync(d.Agent, $"{Base}/tickets/{id}", Ct)).Body, StringComparison.Ordinal);

        // The agent's employment is one of the same person's: the ticket is their own from now on.
        await _h.ExecAsync("update hrm.employments set is_primary = false, person_id = (select person_id from hrm.employments where id = $2) where user_ref = $1", Ct, d.Agent, d.RequesterEmployment);
        var own = await _h.GetAsync(d.Agent, $"{Base}/tickets/{id}", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        Assert.DoesNotContain("A word among us", own.Body, StringComparison.Ordinal);
        Assert.False(own.Json.GetProperty("internalNotes").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{id}/messages", new { body = "mine", @internal = true }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_tickets_merge_and_link_and_the_report_gives_exact_figures()
    {
        var d = await DeskAsync();
        var a = await RaiseAsync(d, "Payslip month wrong");
        var b = await RaiseAsync(d, "Payslip month wrong again");
        var c = await RaiseAsync(d, "Another question");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{a}/links", new { linkedId = c }, Ct)).Status);
        Assert.Contains(c.ToString("D"), (await _h.GetAsync(d.Agent, $"{Base}/tickets/{a}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{a}/merge", new { intoId = a }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{b}/merge", new { intoId = a }, Ct)).Status);
        Assert.Equal("merged", await _h.ScalarAsync<string>("select status from hrm.helpdesk_tickets where id = $1", Ct, b));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{b}/messages", new { body = "x" }, Ct)).Status);

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Agent, $"{Base}/tickets/{a}/messages", new { body = "Done" }, Ct)).Status);
        var report = await _h.GetAsync(d.HrAdmin, $"{Base}/report?companyId={d.Org.Company}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(3, report.Json.GetProperty("total").GetInt32());
        Assert.Equal(1, report.Json.GetProperty("byStatus").GetProperty("merged").GetInt32());
        Assert.Equal(2, report.Json.GetProperty("ageing").GetProperty("0-1").GetInt32()); // the two tickets still live are new
        Assert.Equal("100.0000", report.Json.GetProperty("responseHitRate").GetString()); // one ticket answered in time, none overdue
        Assert.Equal("0.0000", report.Json.GetProperty("satisfaction").GetProperty("average").GetString());

        // R-1560: the same figures leave through the export centre, as measure, key and value, and hold no subject or person.
        Assert.Contains((await _h.GetAsync(d.HrAdmin, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray(), e => e.GetProperty("code").GetString() == "erl.helpdesk");
        await _h.AssignAsync(d.HrAdmin, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var asked = await _h.PostAsync(d.HrAdmin, "/api/itg/exports", new
        {
            source = "hrm.rpt_erl_helpdesk", query = new { companyId = d.Org.Company }, format = "csv", companyId = d.Org.Company, language = "en",
            columns = new[] { "measure", "key", "value" }.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var exportId = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: x => DocumentTestServices.Register(x, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(d.HrAdmin, $"/api/itg/exports/{exportId}", Ct)).Json.GetProperty("status").GetString());
        var file = (await _h.GetAsync(d.HrAdmin, $"/api/itg/exports/{exportId}/download", Ct)).Body;
        Assert.Contains("total,,3", file, StringComparison.Ordinal);
        Assert.Contains("byStatus,merged,1", file, StringComparison.Ordinal);
        Assert.DoesNotContain("Payslip month wrong", file, StringComparison.Ordinal);

        // Only holders of the reports permission read it.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(d.Requester, $"{Base}/report", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_the_deadline_job_announces_a_missed_deadline_once_and_changes_nothing_else()
    {
        var d = await DeskAsync(responseHours: 2, resolutionHours: 4);
        var id = await RaiseAsync(d);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.helpdesk_sla", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.helpdesk.sla_missed' and aggregate_id = $1", id));

        _h.Clock.Advance(TimeSpan.FromHours(3));
        for (var i = 0; i < 2; i++)
        {
            await rig.QueueAsync("hrm.helpdesk_sla", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.helpdesk.sla_missed' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, d.Agent));
        Assert.Equal("open", await _h.ScalarAsync<string>("select status from hrm.helpdesk_tickets where id = $1", Ct, id));
        _h.Clock.Advance(TimeSpan.FromHours(2));
        await rig.QueueAsync("hrm.helpdesk_sla", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.helpdesk.sla_missed' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, d.Agent)); // the resolution deadline, once more
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_setup_is_refused_without_hours_a_queue_or_the_permission()
    {
        var d = await DeskAsync();
        var bad = new { companyId = d.Org.Company, code = "bad1", name = new { en = "Bad", ur = "بد" }, queueId = d.Queue, responseHours = 0, resolutionHours = 8, hoursBasis = "calendar" };
        Assert.Contains("errors.hrm.helpdesk.hours_invalid", (await _h.PostAsync(d.HrAdmin, $"{Base}/categories", bad, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.helpdesk.basis_invalid", (await _h.PostAsync(d.HrAdmin, $"{Base}/categories", new { bad.companyId, bad.code, bad.name, bad.queueId, responseHours = 1, resolutionHours = 8, hoursBasis = "weekdays" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.helpdesk.queue_invalid", (await _h.PostAsync(d.HrAdmin, $"{Base}/categories", new { bad.companyId, bad.code, bad.name, queueId = Guid.NewGuid(), responseHours = 1, resolutionHours = 8, hoursBasis = "calendar" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(d.Requester, $"{Base}/categories", bad, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(d.Agent, $"{Base}/queues", new { companyId = d.Org.Company, code = "x", name = new { en = "x" } }, Ct)).Status);
        Assert.Contains("errors.hrm.helpdesk.routing_invalid", (await _h.PostAsync(d.HrAdmin, $"{Base}/categories", new { companyId = d.Org.Company, bad.code, bad.name, bad.queueId, responseHours = 1, resolutionHours = 8, hoursBasis = "calendar", routing = new[] { new { rule = new { }, queueCode = "missing" } } }, Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task R2928_FR_HRM_ERL_05_a_writer_for_two_companies_opens_the_articles_of_both_and_nobody_else_does()
    {
        var d = await DeskAsync();
        var second = await _h.CompanyAsync(Ct);
        var third = await _h.CompanyAsync(Ct);
        var code = "kc" + Guid.NewGuid().ToString("N")[..8];
        var (_, manager) = await d.Org.HireAsync("employee"); // employed here, HR administrator here and there
        var role = await _h.RoleIdAsync("hr_admin", Ct);
        foreach (var company in new[] { d.Org.Company, second })
        {
            await _h.AssignAsync(manager, role, company, _h.Today.AddDays(-1), null, Ct);
        }

        var platform = await _h.UserAsync(Ct, null, "hr_admin");
        foreach (var (company, title) in new[] { (d.Org.Company, "Here"), (second, "There"), (third, "Elsewhere") })
        {
            var id = await CreatedAsync(platform, "/kb", new { companyId = company, code, language = "en", title, body = "<p>Text</p>" });
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(platform, $"{Base}/kb/{id}/publish", new { }, Ct)).Status);
        }

        async Task<string> TitleAsync(Guid user, Guid? company)
        {
            var read = await _h.GetAsync(user, $"{Base}/kb/by-code/{code}{(company is { } c ? $"?companyId={c}" : string.Empty)}", Ct);
            return read.Status == HttpStatusCode.OK ? read.Json.GetProperty("title").GetString()! : ((int)read.Status).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        Assert.Equal("Here", await TitleAsync(manager, null));
        Assert.Equal("Here", await TitleAsync(manager, d.Org.Company));
        Assert.Equal("There", await TitleAsync(manager, second));
        Assert.Equal("404", await TitleAsync(manager, third)); // outside the companies they write for
        Assert.Equal("Here", await TitleAsync(d.Requester, null)); // a reader reads their own company's, and naming another opens nothing
        Assert.Equal("Here", await TitleAsync(d.Requester, d.Org.Company));
        Assert.Equal("404", await TitleAsync(d.Requester, second));
    }

    [Trait("Requirement", "FR-HRM-ERL-05")]
    [Fact]
    public async Task FR_HRM_ERL_05_the_knowledge_base_has_versions_an_audience_votes_and_suggestions()
    {
        var d = await DeskAsync();
        var code = "kb" + Guid.NewGuid().ToString("N")[..8];
        var made = await _h.PostAsync(d.HrAdmin, $"{Base}/kb", new { companyId = d.Org.Company, code, language = "en", title = "Reset your payslip password", body = "<p>Use <b>My payslips</b> then Password.</p><script>alert(1)</script>", keywords = "slip secret", audienceRule = new { } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();

        // A draft is the writers' only; the body is stored without script.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(d.Requester, $"{Base}/kb/by-code/{code}", Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.kb_article_versions where article_id = $1 and body like '%script%'", id));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.HrAdmin, $"{Base}/kb/{id}/publish", new { }, Ct)).Status);
        var read = await _h.GetAsync(d.Requester, $"{Base}/kb/by-code/{code}", Ct);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Contains("Reset your payslip password", read.Body, StringComparison.Ordinal);
        Assert.Contains(code, (await _h.GetAsync(d.Requester, $"{Base}/kb?search=payslip", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(code, (await _h.GetAsync(d.Requester, $"{Base}/kb?search=holiday", Ct)).Body, StringComparison.Ordinal);

        // The requester typing a subject is offered the article, and the ticket keeps what was offered.
        Assert.Contains(code, (await _h.GetAsync(d.Requester, $"{Base}/suggestions?subject=payslip%20password", Ct)).Body, StringComparison.Ordinal);
        var ticket = await RaiseAsync(d, "Cannot reset my payslip password", "Please help with the secret.");
        Assert.True(await _h.ScalarAsync<bool>("select kb_suggested::text like '%' || $2 || '%' from hrm.helpdesk_tickets where id = $1", Ct, ticket, code));

        // One vote each; a new version is a draft text until published; the readers keep the published one.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(d.Requester, $"{Base}/kb/by-code/{code}/vote", new { helpful = true }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(d.Requester, $"{Base}/kb/by-code/{code}/vote", new { helpful = false }, Ct)).Status);
        Assert.Equal(1, await _h.ScalarAsync<int>("select helpful_yes from hrm.kb_articles where id = $1", Ct, id));
        var version = await _h.PostAsync(d.HrAdmin, $"{Base}/kb/{id}/versions", new { language = "en", title = "Reset your payslip password (new)", body = "<p>New steps.</p>" }, Ct);
        Assert.True(version.Status == HttpStatusCode.Created, version.Body);
        Assert.Contains("Reset your payslip password\"", (await _h.GetAsync(d.Requester, $"{Base}/kb/by-code/{code}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(d.HrAdmin, $"{Base}/kb/{id}/publish", new { }, Ct)).Status);
        Assert.Contains("(new)", (await _h.GetAsync(d.Requester, $"{Base}/kb/by-code/{code}", Ct)).Body, StringComparison.Ordinal);

        // A published text is never changed: the database refuses it.
        await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.kb_article_versions set title = 'x' where article_id = $1", Ct, id));

        // An audience rule keeps the article from everybody it does not name.
        var narrow = "kn" + Guid.NewGuid().ToString("N")[..8];
        var hidden = await _h.PostAsync(d.HrAdmin, $"{Base}/kb", new { companyId = d.Org.Company, code = narrow, language = "en", title = "Secret handbook", body = "<p>Only some.</p>", audienceRule = new { all = new[] { new { attribute = "employee_type", op = "in", values = new[] { "no_such_type" } } } } }, Ct);
        if (hidden.Status == HttpStatusCode.Created)
        {
            await _h.PostAsync(d.HrAdmin, $"{Base}/kb/{hidden.Json.GetProperty("id").GetGuid()}/publish", new { }, Ct);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(d.Requester, $"{Base}/kb/by-code/{narrow}", Ct)).Status);
        }
    }
}
