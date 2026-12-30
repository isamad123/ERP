using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Privacy;

/// <summary>
/// S1.93 (CR-219, R-2847, R-2848; GHR-05, FR-HRM-PRV-04): an erasure that stops halfway keeps what it did, and one person has one waiting request of a kind, also when several are sent at once. Periods are
/// fictional (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PrivacyErasureTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Requests = "/api/hrm/privacy-requests";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(SettlementRig Rig, Guid Person)> LeaverAsync()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (employment, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        var contact = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/contacts", new { kind = "mobile", value = "0300-4440004", isPrimary = true }, Ct);
        Assert.True(contact.Status == HttpStatusCode.Created, contact.Body);
        var child = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/relations", new { relation = "child", fullName = "TEST Child", dateOfBirth = "2015-02-02", isDependent = true }, Ct);
        Assert.True(child.Status == HttpStatusCode.Created, child.Body);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
        foreach (var category in new[] { "contact", "family" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        return (r, person);
    }

    [Fact]
    public async Task S193_R_2847_GHR_05_an_erasure_that_stops_between_two_steps_keeps_what_the_first_did_and_the_end_adds_both_runs_up()
    {
        var (r, person) = await LeaverAsync();
        string[] both = ["contact", "family"];
        var asked = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten", categories = both }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.erasure_approval", request, r.O.Approver)).Status);

        // The second step fails: the family rows of this person refuse a change.
        await _h.ExecAsync($"""
            create function hrm.test_s193_stop() returns trigger language plpgsql as $f$ begin raise exception 'TEST stop'; end $f$;
            create trigger test_s193_stop before update on hrm.person_relations for each row when (old.person_id = '{person}'::uuid) execute function hrm.test_s193_stop();
            """, Ct);
        try
        {
            HttpStatusCode? stopped = null;
            try
            {
                stopped = (await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct)).Status;
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                // The in-process host hands an unexpected failure to its caller.
            }

            Assert.NotEqual(HttpStatusCode.OK, stopped);
        }
        finally
        {
            await _h.ExecAsync("drop trigger test_s193_stop on hrm.person_relations; drop function hrm.test_s193_stop();", Ct);
        }

        // Halfway: the contact is gone, the request still waits and says what was done and what was under way.
        Assert.Equal(("approved", 0L), (await _h.ScalarAsync<string>("select status from hrm.privacy_requests where id = $1", Ct, request), await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, person)));
        var halfway = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1", Ct, request)).RootElement.GetProperty("progress").GetProperty(person.ToString());
        Assert.Equal(("contact", 1), (halfway.GetProperty("done")[0].GetProperty("category").GetString(), halfway.GetProperty("done")[0].GetProperty("deleted").GetInt32()));
        Assert.Equal(["family"], halfway.GetProperty("running").EnumerateArray().Select(c => c.GetString()));

        // Completed later: the record of the whole names both, and that the second step was interrupted once.
        var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        var whole = done.Json.GetProperty("outcome").GetProperty("subjects")[0];
        var steps = whole.GetProperty("done").EnumerateArray().ToDictionary(d => d.GetProperty("category").GetString()!, d => (d.GetProperty("deleted").GetInt32(), d.GetProperty("anonymised").GetInt32()));
        Assert.Equal((1, 0), steps["contact"]);
        Assert.Equal((0, 1), steps["family"]);
        Assert.Equal(["family"], whole.GetProperty("interrupted").EnumerateArray().Select(c => c.GetString()));
        var stored = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1 and status = 'completed'", Ct, request)).RootElement;
        Assert.False(stored.TryGetProperty("progress", out _));
        Assert.Equal(2, stored.GetProperty("subjects")[0].GetProperty("done").GetArrayLength());
    }

    [Fact]
    public async Task S193_R_2848_FR_HRM_PRV_04_of_several_requests_for_one_person_sent_at_once_one_waits_and_the_others_are_refused()
    {
        var (r, person) = await LeaverAsync();
        foreach (var kind in new[] { "erasure", "access" })
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _h.PostAsync(r.Hr, Requests, new { kind, personId = person, reason = "TEST sent at once" }, Ct)));
            Assert.Single(answers, a => a.Status == HttpStatusCode.Created);
            Assert.All(answers.Where(a => a.Status != HttpStatusCode.Created), a => Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.privacy.pending"), (a.Status, a.Json.GetProperty("title").GetString())));
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.privacy_requests where person_id = $1 and kind = $2", Ct, person, kind));
        }
    }
    [Fact]
    public async Task S193_R_2856_FR_HRM_PRV_04_how_long_a_company_keeps_its_data_is_told_only_to_those_who_answer_its_privacy_requests()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var other = await _h.CompanyAsync(Ct);
        await r.SettingAsync("hrm.privacy.retention.contact", 7);
        var (mine, theirs, whole) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct), await _h.UserAsync(Ct));
        var role = await _h.RoleAsync(Ct, ["hrm.privacy_requests.manage"], [("*", "all")]);
        await _h.AssignAsync(mine, role, r.Company, r.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(theirs, role, other, r.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(whole, role, null, r.Today.AddDays(-1), null, Ct);

        async Task<(HttpStatusCode, string?)> PeriodAsync(Guid user, Guid company)
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/privacy/categories?companyId={company}", Ct);
            return (answer.Status, answer.Status == HttpStatusCode.OK ? answer.Json.EnumerateArray().Single(c => c.GetProperty("code").GetString() == "contact").GetProperty("retentionMonths").GetRawText() : null);
        }

        Assert.Equal((HttpStatusCode.OK, "7"), await PeriodAsync(mine, r.Company));
        Assert.Equal((HttpStatusCode.OK, "7"), await PeriodAsync(whole, r.Company));
        Assert.Equal((HttpStatusCode.OK, "null"), await PeriodAsync(theirs, other));
        Assert.Equal((HttpStatusCode.NotFound, null), await PeriodAsync(theirs, r.Company));
        Assert.Equal((HttpStatusCode.NotFound, null), await PeriodAsync(mine, other));

        // Without a company nobody is told a period: the kinds of data and what an erasure does with each.
        var kinds = await _h.GetAsync(theirs, "/api/hrm/privacy/categories", Ct);
        Assert.Equal(HttpStatusCode.OK, kinds.Status);
        Assert.All(kinds.Json.EnumerateArray(), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("retentionMonths").ValueKind));
    }

    [Fact]
    public async Task S193_R_2858_FR_HRM_PRV_04_a_run_over_several_people_writes_one_entry_of_the_change_log_for_each_person_and_a_lost_one_loses_no_step()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var people = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var (employment, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
            var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/contacts", new { kind = "mobile", value = "0300-555000" + i, isPrimary = true }, Ct)).Status);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/relations", new { relation = "child", fullName = "TEST Child", dateOfBirth = "2015-02-02", isDependent = true }, Ct)).Status);
            await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
            people.Add(person);
        }

        foreach (var category in new[] { "contact", "family" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        // An earlier run of another request was lost before a step reported back, and its person is found no more (R-2888).
        var (lost, gone) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await _h.ExecAsync("""
            insert into hrm.privacy_requests (id, company_id, request_no, kind, received_on, reason, categories, plan, outcome, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'PRV-TEST-' || substr($1::text, 25), 'retention', current_date, 'TEST lost run', '{}',
                jsonb_build_object('subjects', jsonb_build_array(jsonb_build_object('personId', $3, 'personNo', 'TEST', 'items', '[{"category":"contact","outcome":"allowed"}]'::jsonb))),
                jsonb_build_object('progress', jsonb_build_object($3::text, '{"done":[],"interrupted":[],"running":["contact","family"]}'::jsonb)), 'approved', now(), $4, now(), $4, 1)
            """, Ct, lost, r.Company, gone, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);

        await r.SettingAsync("hrm.privacy.retention.mode", "automatic");
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var queued = await jobs.QueueAsync("hrm.retention_purge", ct: Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
            var status = await jobs.StatusAsync(queued, Ct);
            Assert.True(status == "succeeded", string.Join(" | ", await jobs.LogsAsync(queued, Ct)));
        }

        var unfound = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1 and status = 'completed'", Ct, lost)).RootElement.GetProperty("subjects")[0];
        Assert.Equal(["contact", "family"], unfound.GetProperty("interrupted").EnumerateArray().Select(c => c.GetString()));

        var run = await _h.ScalarAsync<Guid>("select id from hrm.privacy_requests where company_id = $1 and kind = 'retention' and id <> $2 and status = 'completed'", Ct, r.Company, lost);
        var whole = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1", Ct, run)).RootElement;
        Assert.False(whole.TryGetProperty("progress", out _));
        Assert.Equal(people.Order(), whole.GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("personId").GetGuid()).Order());
        Assert.All(whole.GetProperty("subjects").EnumerateArray(), s => Assert.Equal(["contact", "family"], s.GetProperty("done").EnumerateArray().Select(d => d.GetProperty("category").GetString()).Order()));

        // The change log: the request made, one result for each person with nobody else in it, the request completed. Eight steps add nothing of their own.
        Assert.Equal(1L, await LoggedAsync(run, "create"));
        Assert.Equal(4L, await LoggedAsync(run, "update"));
        Assert.Equal(1L, await LoggedAsync(run, "status"));
        foreach (var person in people)
        {
            Assert.Equal(1L, await _h.ScalarAsync<long>("""
                select count(*) from aud.change_log where entity_type = 'hrm.privacy_requests' and entity_id = $1 and action = 'update'
                  and changes::text like '%' || $2 || '%' and (select count(*) from regexp_matches(changes::text, '"personId"', 'g')) = 1
                """, Ct, run, person.ToString()));
        }
    }

    /// <summary>An approval type of HR whose requests repeat a personal value says with which category its copies are erased (R-3346); a new one fails here until somebody decides.</summary>
    [Fact]
    public void X3_GHR_05_every_approval_type_of_HR_with_a_personal_field_has_its_place_in_the_erasure()
    {
        using var file = typeof(Erp.Hrm.Infrastructure.Privacy.HrmPersonalData).Assembly.GetManifestResourceStream(
            typeof(Erp.Hrm.Infrastructure.Privacy.HrmPersonalData).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("workflow.json", StringComparison.Ordinal)))!;
        using var manifest = JsonDocument.Parse(file);
        var types = manifest.RootElement.GetProperty("document_types").EnumerateArray()
            .Where(t => t.GetProperty("fields").EnumerateArray().Any(f => f.TryGetProperty("class", out var c) && c.GetString() is "personal" or "restricted"))
            .Select(t => t.GetProperty("code").GetString()!).Order(StringComparer.Ordinal);
        Assert.Equal(types, Erp.Hrm.Infrastructure.Privacy.HrmPersonalData.RequestCopies.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task X3_GHR_05_FR_HRM_PRV_04_an_erasure_takes_the_values_out_of_approval_requests_and_waiting_changes_and_leaves_the_decisions()
    {
        const string street = "TEST 77 Lane of the erased";
        const string holder = "TEST Holder of the account";
        const string why = "TEST the account of the spouse";
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (employment, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var (neighbour, neighbourUser) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

        // A decided change of the address of each, and a change of a bank account that still waits for a second person.
        foreach (var (who, line) in new[] { (user, street), (neighbourUser, "TEST 78 Lane of the neighbour") })
        {
            var asked = await _h.PostAsync(who, "/api/hrm/me/change-requests", new { kind = "address", proposed = new { kind = "current", address = new { line1 = line, city = "Lahore" } } }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var request = await _h.ScalarAsync<Guid>("select r.id from hrm.change_requests r join hrm.employments e on e.id = r.employment_id where e.user_ref = $1", Ct, who);
            var decided = await r.DecideAsync("hrm.change_request", request, r.O.Approver, "reject");
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        }

        await r.SettingAsync("hrm.bank_accounts.requires_approval", true);
        foreach (var (id, title) in new[] { (employment, holder), (neighbour, "TEST Neighbour's account") })
        {
            var held = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{id}/bank-accounts", new
            {
                reason = why,
                changes = new[] { new { action = "add", paymentMode = "cash", accountTitle = title, splitKind = "percent", splitValue = 10, priority = 2, validFrom = SettlementRig.Iso(r.Today) } },
            }, Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        }

        Task<long> FoundAsync(string text) => _h.ScalarAsync<long>("""
            select (select count(*) from wf.workflow_instances where context::text like '%' || $1 || '%' or route_values::text like '%' || $1 || '%')
                + (select count(*) from wf.workflow_history where details::text like '%' || $1 || '%')
                + (select count(*) from iam.maker_checker_requests where payload::text like '%' || $1 || '%' or reason like '%' || $1 || '%')
            """, Ct, text);
        Assert.True(await FoundAsync(street) >= 1);
        Assert.True(await FoundAsync(holder) >= 1);
        Assert.Equal(2L, await FoundAsync(why));

        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
        await _h.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, user);
        foreach (var category in new[] { "requests", "contact", "family", "qualifications", "documents", "identity", "payroll", "employment", "time", "tasks", "cases", "helpdesk", "assets", "engagement" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        foreach (var categories in new[] { new[] { "requests" }, ["identity", "account", "audit_values"] })
        {
            var asked = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten", categories }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
            var request = asked.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.erasure_approval", request, r.O.Approver)).Status);
            var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }

        Assert.Equal("Erased", await _h.ScalarAsync<string>("select first_name from hrm.persons where id = $1", Ct, person));
        Assert.Equal((0L, 0L, 1L), (await FoundAsync(street), await FoundAsync(holder), await FoundAsync(why))); // the reason somebody typed goes too; the neighbour's stays
        Assert.Equal("expired", await _h.ScalarAsync<string>("select status from iam.maker_checker_requests where subject_id = $1", Ct, employment)); // nobody approves an emptied change

        // The decision itself stays: who, when, with what result. A neighbour's requests are untouched.
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from wf.workflow_history h join wf.workflow_instances i on i.id = h.instance_id join hrm.change_requests c on c.id = i.document_id where c.employment_id = $1 and h.actor_id = $2 and h.event like 'reject%'", Ct, employment, r.O.Approver));
        Assert.True(await FoundAsync("TEST 78 Lane of the neighbour") >= 1);
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from iam.maker_checker_requests where subject_id = $1", Ct, neighbour));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type in ('wf.workflow_instances', 'iam.maker_checker_requests') and (changes::text like '%' || $1 || '%' or changes::text like '%' || $2 || '%')", Ct, street, holder));

        // Outside an erasure the history of a request takes no change, and inside one only the taking out of values.
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update wf.workflow_history set details = '{}'::jsonb where instance_id = (select id from wf.workflow_instances limit 1)", Ct));
        Assert.Contains("history", refused.Message + refused.ConstraintName, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("""
            select set_config('erp.person_erasure', 'on', false);
            update wf.workflow_history set event = 'approved' where instance_id = (select id from wf.workflow_instances limit 1)
            """, Ct));
    }

    private static readonly string[] TheIdentity = ["identity", "account", "audit_values"];

    [Fact]
    public async Task X3_GHR_05_FR_HRM_PRV_04_an_erasure_takes_every_photo_and_the_papers_of_requests_about_time_and_leaves_receipts()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (employment, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var (neighbour, neighbourUser) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        Task<Guid> PersonAsync(Guid of) => _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, of);
        var person = await PersonAsync(employment);
        async Task<Guid> FileAsync(Guid by, Guid of)
        {
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(by));
            using var form = new MultipartFormDataContent { { new StringContent("hrm.person_photos"), "OwnerType" }, { new StringContent(of.ToString()), "OwnerId" } };
            var file = new ByteArrayContent([.. SelfService.MyProfileTests.Png(), .. Guid.NewGuid().ToByteArray()]);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            form.Add(file, "File", "one.png");
            using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, text);
            return System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
        }

        // Two photos nobody took into the record, a paper of a request of each kind, and the receipt of a claim.
        var gone = new List<Guid> { await FileAsync(user, person), await FileAsync(user, person) };
        async Task<Guid> PaperAsync(string table)
        {
            var record = (Guid)(await _h.RowAsync(table, r.O.Company, new Dictionary<string, object?> { ["employment_id"] = employment }, Ct))["id"]!;
            var file = await FileAsync(user, person);
            await _h.ExecAsync("update doc.files set owner_type = $2, owner_id = $3 where id = $1", Ct, file, table, record);
            return file;
        }

        foreach (var table in new[] { "hrm.duty_requests", "hrm.regularization_requests", "hrm.leave_requests" })
        {
            gone.Add(await PaperAsync(table));
        }

        Guid[] kept = [await PaperAsync("hrm.expense_claims"), await FileAsync(neighbourUser, await PersonAsync(neighbour))];
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
        await _h.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, user);
        foreach (var category in new[] { "requests", "contact", "family", "qualifications", "documents", "identity", "payroll", "employment", "time", "tasks", "cases", "helpdesk", "assets", "engagement" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        var asked = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten", categories = TheIdentity }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.erasure_approval", request, r.O.Approver)).Status);
        var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);

        Task<long> StoredAsync(IEnumerable<Guid> files) => _h.ScalarAsync<long>("select count(*) from doc.files where id = any($1) and status <> 'deleted' and storage_key <> $2", Ct, files.ToArray(), Kernel.Contracts.Documents.FileStatuses.PurgedKey);
        Assert.Equal((0L, 2L), (await StoredAsync(gone), await StoredAsync(kept)));
    }

    private Task<long> LoggedAsync(Guid request, string action) =>
        _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.privacy_requests' and entity_id = $1 and action = $2", Ct, request, action);
}
