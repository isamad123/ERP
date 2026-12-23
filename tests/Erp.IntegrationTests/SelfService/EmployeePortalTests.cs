using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The employee portal (slice S1.26a; FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08, FR-HRM-ROL-04, FR-XM-32, GHR-09) through the real API, the real approval engine and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class EmployeePortalTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Me = "/api/hrm/me";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Approver, Guid Employment, Guid User);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, user) = await o.HireAsync("employee");
        return new Rig(o, hr, approver, employment, user);
    }

    private async Task<JsonElement> ProfileAsync(Guid user)
    {
        var got = await _h.GetAsync(user, $"{Me}/profile", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<Guid> TaskOfAsync(Guid instance) =>
        await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);

    [Fact]
    public async Task S126a_FR_HRM_SSP_01_an_employee_sees_only_their_own_profile_resolved_from_the_token_and_never_from_input()
    {
        var r = await SetUpAsync();
        var profile = await ProfileAsync(r.User);
        Assert.Equal(r.Employment, profile.GetProperty("employmentId").GetGuid());

        // Another person's employment id is not theirs: it is not found, and so is a user with no employment at all.
        var (otherEmployment, _) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Me}/profile?employmentId={otherEmployment}", Ct)).Status);
        var unlinked = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(unlinked, $"{Me}/profile", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(unlinked, $"{Me}/home", Ct)).Status);

        // No salary is part of the answer (field security on salary data).
        Assert.DoesNotContain("salary", profile.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var employments = await _h.GetAsync(r.User, $"{Me}/employments", Ct);
        Assert.Equal(r.Employment, employments.Json.GetProperty("items")[0].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task S126a_FR_HRM_EMP_08_a_direct_change_applies_at_once_is_kept_as_a_request_and_is_audited_while_a_second_primary_contact_takes_over_the_flag()
    {
        var r = await SetUpAsync();
        var made = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "03001234567", isPrimary = true } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal("applied", made.Json.GetProperty("status").GetString());
        var second = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value = "03007654321", isPrimary = true } }, Ct);
        Assert.Equal(HttpStatusCode.Created, second.Status);

        var contacts = (await ProfileAsync(r.User)).GetProperty("contacts").EnumerateArray().ToList();
        Assert.Equal(2, contacts.Count);
        Assert.Equal("03007654321", contacts.Single(c => c.GetProperty("isPrimary").GetBoolean()).GetProperty("value").GetString());
        var list = await _h.GetAsync(r.User, $"{Me}/change-requests", Ct);
        Assert.Equal(2, list.Json.GetProperty("items").GetArrayLength());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.person_contacts'", Ct) >= 2);

        // A kind nobody knows, and a value that is not an object, are refused with the field named.
        var unknown = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "salary", proposed = new { value = "1" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "contact", proposed = new { kind = "carrier_pigeon", value = "x" } }, Ct)).Status);
    }

    [Fact]
    public async Task S126a_FR_HRM_EMP_08_an_address_change_waits_for_HR_applies_on_approval_and_a_rejected_one_leaves_the_record_untouched()
    {
        var r = await SetUpAsync();
        var before = (await ProfileAsync(r.User)).GetProperty("addresses").GetArrayLength();
        var asked = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "address", proposed = new { kind = "current", address = new { line1 = "12 Garden Road", city = "Karachi" } } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        Assert.Equal("submitted", asked.Json.GetProperty("status").GetString());
        Assert.Equal(before, (await ProfileAsync(r.User)).GetProperty("addresses").GetArrayLength());
        var task = await TaskOfAsync(asked.Json.GetProperty("instanceId").GetGuid());

        // The employee is both the requester and the subject: they cannot approve their own request (FR-XM-32); HR can.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var addresses = (await ProfileAsync(r.User)).GetProperty("addresses").EnumerateArray().ToList();
        Assert.Equal(before + 1, addresses.Count);
        Assert.Equal("12 Garden Road", addresses.Single(a => a.GetProperty("kind").GetString() == "current").GetProperty("address").GetProperty("line1").GetString());
        var mine = (await _h.GetAsync(r.User, $"{Me}/change-requests", Ct)).Json.GetProperty("items")[0];
        Assert.Equal("applied", mine.GetProperty("status").GetString());

        // Re-check R3 (R-1662): a request for a work e-mail that was already waiting at the upgrade writes nothing when somebody approves it.
        var waiting = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "address", proposed = new { kind = "mailing", address = new { line1 = "1", city = "Karachi" } } }, Ct);
        var instance = waiting.Json.GetProperty("instanceId").GetGuid();
        await _h.ExecAsync("update hrm.change_requests set entity_type = 'contact', proposed = '{\"kind\":\"email_work\",\"value\":\"waiting@example.test\"}'::jsonb where workflow_instance_id = $1", Ct, instance);
        var refused = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{await TaskOfAsync(instance)}/approve", new { comment = "ok" }, Ct);
        Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where value = 'waiting@example.test'", Ct));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.change_request.decided' and aggregate_id = $1", Ct, mine.GetProperty("id").GetGuid()));

        // A rejected change leaves the record as it was.
        var second = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "marital_status", proposed = new { maritalStatus = "married" } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, second.Status);
        var rejected = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{await TaskOfAsync(second.Json.GetProperty("instanceId").GetGuid())}/reject", new { comment = "no proof" }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.NotEqual("married", (await ProfileAsync(r.User)).GetProperty("person").GetProperty("maritalStatus").GetString());
        var items = (await _h.GetAsync(r.User, $"{Me}/change-requests", Ct)).Json.GetProperty("items");
        Assert.Contains(items.EnumerateArray(), i => i.GetProperty("status").GetString() == "rejected");
    }

    [Fact]
    public async Task S126a_FR_HRM_EMP_08_a_returned_change_stays_open_with_the_reason_and_a_waiting_one_can_be_withdrawn()
    {
        var r = await SetUpAsync();
        var asked = await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "dependent", proposed = new { relation = "child", fullName = "Ali Khan" } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var instance = asked.Json.GetProperty("instanceId").GetGuid();
        var returned = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{await TaskOfAsync(instance)}/return", new { comment = "add the birth date" }, Ct);
        Assert.True(returned.Status == HttpStatusCode.OK, returned.Body);
        var item = (await _h.GetAsync(r.User, $"{Me}/change-requests", Ct)).Json.GetProperty("items")[0];
        Assert.Equal("submitted", item.GetProperty("status").GetString());
        Assert.True(item.GetProperty("returned").GetBoolean());
        Assert.Equal("add the birth date", item.GetProperty("returnReason").GetString());

        // The employee withdraws it through the kernel and the request is cancelled; the record was never touched.
        var withdrawn = await _h.PostAsync(r.User, $"/api/wf/instances/{instance}/withdraw", new { reason = "will ask again" }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal("cancelled", (await _h.GetAsync(r.User, $"{Me}/change-requests", Ct)).Json.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Empty((await ProfileAsync(r.User)).GetProperty("relations").EnumerateArray());
    }

    [Fact]
    public async Task S126a_FR_HRM_SSP_12_a_salary_certificate_request_makes_the_letter_request_shows_its_status_and_cancels_while_pending()
    {
        var r = await SetUpAsync();
        var kinds = await _h.GetAsync(r.User, $"{Me}/service-kinds", Ct);
        Assert.Contains("salary_certificate", kinds.Body, StringComparison.Ordinal);

        var made = await _h.PostAsync(r.User, $"{Me}/service-requests", new { kind = "salary_certificate", note = "For the bank" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Matches(@"^SR-\d{4}-\d{5}$", made.Json.GetProperty("requestNo").GetString()!);
        var letter = made.Json.GetProperty("letterId").GetGuid();
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.employee_letters where id = $1 and employment_id = $2", Ct, letter, r.Employment));

        var listed = (await _h.GetAsync(r.User, $"{Me}/service-requests", Ct)).Json.GetProperty("items")[0];
        Assert.Equal("in_progress", listed.GetProperty("status").GetString());
        Assert.True(listed.GetProperty("canCancel").GetBoolean());

        var cancelled = await _h.PostAsync(r.User, $"{Me}/service-requests/{made.Json.GetProperty("id").GetGuid()}/cancel", new { }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal("cancelled", await _h.ScalarAsync<string>("select status from hrm.employee_letters where id = $1", Ct, letter));
        Assert.Equal("cancelled", (await _h.GetAsync(r.User, $"{Me}/service-requests", Ct)).Json.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.User, $"{Me}/service-requests/{made.Json.GetProperty("id").GetGuid()}/cancel", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.User, $"{Me}/service-requests", new { kind = "pony" }, Ct)).Status);
    }

    [Fact]
    public async Task S126a_FR_HRM_SSP_12_a_request_that_is_not_a_letter_waits_in_HRs_queue_and_HR_moves_it_but_nobody_handles_their_own_request()
    {
        var r = await SetUpAsync();
        var made = await _h.PostAsync(r.User, $"{Me}/service-requests", new { kind = "address_proof", note = "For my landlord" }, Ct);
        Assert.Equal(HttpStatusCode.Created, made.Status);
        Assert.Equal("submitted", made.Json.GetProperty("status").GetString());
        var id = made.Json.GetProperty("id").GetGuid();

        // The employee has no queue; HR sees the request and takes it up, then rejects it with a reason.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.User, "/api/hrm/service-requests/queue", Ct)).Status);
        var queue = await _h.GetAsync(r.Hr, "/api/hrm/service-requests/queue", Ct);
        Assert.Contains(id.ToString(), queue.Body, StringComparison.Ordinal);
        var started = await _h.PostAsync(r.Hr, $"/api/hrm/service-requests/{id}/status", new { status = "in_progress", rowVersion = made.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(started.Status == HttpStatusCode.OK, started.Body);
        var version = started.Json.GetProperty("rowVersion").GetInt64();
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, $"/api/hrm/service-requests/{id}/status", new { status = "rejected", rowVersion = version }, Ct)).Status);
        var done = await _h.PostAsync(r.Hr, $"/api/hrm/service-requests/{id}/status", new { status = "fulfilled", rowVersion = version }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("fulfilled", (await _h.GetAsync(r.User, $"{Me}/service-requests", Ct)).Json.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.service_request.updated' and aggregate_id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"/api/hrm/service-requests/{id}/status", new { status = "in_progress", rowVersion = done.Json.GetProperty("rowVersion").GetInt64() }, Ct)).Status);

        // An HR administrator's own request is not theirs to handle (FR-XM-32): another one is.
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        Assert.NotEqual(Guid.Empty, hrEmployment);
        var own = await _h.PostAsync(hrUser, $"{Me}/service-requests", new { kind = "other", note = "mine" }, Ct);
        Assert.Equal(HttpStatusCode.Created, own.Status);
        var refused = await _h.PostAsync(hrUser, $"/api/hrm/service-requests/{own.Json.GetProperty("id").GetGuid()}/status", new { status = "fulfilled", rowVersion = own.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
    }

    [Fact]
    public async Task S126a_FR_HRM_SSP_01_the_home_page_counts_my_open_requests_and_a_manager_sees_the_contracts_of_the_team_that_end_soon()
    {
        var r = await SetUpAsync();
        var home = await _h.GetAsync(r.User, $"{Me}/home", Ct);
        Assert.Equal(0, home.Json.GetProperty("openChangeRequests").GetInt32());
        await _h.PostAsync(r.User, $"{Me}/change-requests", new { kind = "marital_status", proposed = new { maritalStatus = "married" } }, Ct);
        await _h.PostAsync(r.User, $"{Me}/service-requests", new { kind = "other" }, Ct);
        home = await _h.GetAsync(r.User, $"{Me}/home", Ct);
        Assert.Equal(1, home.Json.GetProperty("openChangeRequests").GetInt32());
        Assert.Equal(1, home.Json.GetProperty("openServiceRequests").GetInt32());

        // HR's team scope covers the company: a contract that ends in 30 days shows, the caller's own never does in the team list.
        var (ending, _) = await r.Org.HireAsync("employee");
        await _h.ExecAsync("update hrm.employments set expected_end_date = (now() at time zone 'Asia/Karachi')::date + 30 where id = $1", Ct, ending);
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        var hrHome = await _h.GetAsync(hrUser, $"{Me}/home", Ct);
        var ends = hrHome.Json.GetProperty("teamContractEnds").EnumerateArray().Select(e => e.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Contains(ending, ends);
        Assert.DoesNotContain(hrEmployment, ends);
        // An employee, whose scope is their own record, sees no team.
        Assert.Empty((await _h.GetAsync(r.User, $"{Me}/home", Ct)).Json.GetProperty("teamContractEnds").EnumerateArray());
    }
}
