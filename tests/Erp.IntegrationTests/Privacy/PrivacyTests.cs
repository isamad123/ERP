using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Privacy;

/// <summary>
/// The privacy tools of slice S1.53a through the real API, the real workflow, the real file store and a real PostgreSQL: GHR-05 and FR-HRM-PRV-10 (a copy of a person's data
/// holds every module's records of that person and nobody else's, delivered through the vault and destroyed after it expires; correction keeps the replaced value; an erasure of a
/// person with payroll history anonymises what is allowed and refuses what retention keeps, with the reason), FR-HRM-PRV-04 (a retention run lists expired data for approval or
/// erases it per setting, never past a legal hold, and each run is audited) and FR-XM-32 (nobody approves their own request, nobody handles a request about themselves).
/// <para><b>Every retention period here is FICTIONAL and for tests only</b>; none stands for any law (AS-4, R-203). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "NFR-06")]
[Trait("Requirement", "NFR-19")]
public sealed partial class PrivacyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Requests = "/api/hrm/privacy-requests";
    private static readonly string[] IdentityOnly = ["identity"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Guid> PersonOfAsync(Guid employment) => _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

    private async Task<Guid> ContactAsync(SettlementRig r, Guid person, string value)
    {
        var added = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/contacts", new { kind = "mobile", value, isPrimary = true }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        return added.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The employment left <paramref name="daysAgo"/> days ago (written by SQL as S1.25b's completion leaves it).</summary>
    private Task LeftAsync(Guid employment, int daysAgo, SettlementRig r) =>
        _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-daysAgo), employment);

    private async Task<Guid> AskAsync(SettlementRig r, object body, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var asked = await _h.PostAsync(r.Hr, Requests, body, Ct);
        Assert.True(asked.Status == expected, asked.Body);
        return expected == HttpStatusCode.Created ? asked.Json.GetProperty("id").GetGuid() : Guid.Empty;
    }

    private Task<string> StatusAsync(Guid request) => _h.ScalarAsync<string>("select status from hrm.privacy_requests where id = $1", Ct, request);

    private async Task RunJobAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync("hrm.retention_purge", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct); // the worker's file store is the harness's
        var status = await jobs.StatusAsync(run, Ct);
        Assert.True(status == "succeeded", status + ": " + string.Join(" | ", await jobs.LogsAsync(run, Ct)));
    }

    /// <summary>TEST ONLY retention periods of the rig's company (fictional months).</summary>
    private static async Task PeriodsAsync(SettlementRig r, params (string Category, int Months)[] periods)
    {
        foreach (var (category, months) in periods)
        {
            await r.SettingAsync("hrm.privacy.retention." + category, months);
        }
    }

    private static readonly string[] Permanent = ["permanent"];

    [Fact]
    public async Task GHR_05_FR_HRM_PRV_10_FR_XM_32_a_copy_holds_every_module_s_records_of_the_person_and_nobody_else_s_and_is_destroyed_after_it_expires()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (subject, subjectUser) = await r.HireAsync(r.LastMonth.AddYears(-1), 50_000m);
        var (other, otherUser) = await r.HireAsync(r.LastMonth.AddYears(-1), 60_000m);
        var person = await PersonOfAsync(subject);
        var otherPerson = await PersonOfAsync(other);
        await ContactAsync(r, person, "0300-1110001");
        await ContactAsync(r, otherPerson, "0300-2220002");
        var relative = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/relations", new { relation = "child", fullName = "TEST Child", dateOfBirth = "2015-02-02", isDependent = true, identifier = "35202-9876543-1" }, Ct);
        Assert.True(relative.Status == HttpStatusCode.Created, relative.Body);
        // A day result of the person, worked out by the engine and stored in the compact form (S1.52b, CR-130 c).
        var policyFrom = r.O.Today.AddDays(-120);
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "attendance", Attendance.ReportOrg.PolicyParameters, policyFrom, Ct);
        var policySet = await _h.ActivateSetAsync(r.Hr, r.Company, "attendance", policyFrom, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(policySet.Status == HttpStatusCode.OK, policySet.Body);
        var shift = await r.O.ShiftAsync("09:00", "18:00");
        var worked = r.O.Today.AddDays(-3);
        await r.O.RosterAsync(subject, shift, worked);
        await r.O.PunchAsync(subject, (Attendance.ReportOrg.At(worked, "09:00"), "in"), (Attendance.ReportOrg.At(worked, "18:00"), "out"));
        await r.O.ProcessAsync(subject, worked, worked);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_days where employment_id = $1 and explanation -> 'v' = '2'::jsonb", Ct, subject));

        // Nobody handles a request about themselves, and the person must exist in the caller's scope (FR-XM-32).
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(subjectUser, Requests, new { kind = "access", personId = person, reason = "TEST mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, Requests, new { kind = "access", personId = person }, Ct)).Status); // a reason is required
        var request = await AskAsync(r, new { kind = "access", personId = person, reason = "TEST the employee asked for a copy", language = "en" });
        await AskAsync(r, new { kind = "access", personId = person, reason = "TEST again" }, HttpStatusCode.Conflict); // one waiting request of a kind per person
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct)).Status); // not approved yet

        // The requester cannot approve it; another HR administrator does.
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync("hrm.privacy_request", request, r.Hr)).Status);
        var decided = await r.DecideAsync("hrm.privacy_request", request, r.O.Approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("approved", await StatusAsync(request));

        var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal("completed", await StatusAsync(request));
        var files = done.Json.GetProperty("files").EnumerateArray().Select(f => f.GetGuid()).ToList();
        Assert.Equal(2, files.Count);
        var entry = done.Json.GetProperty("documentId").GetGuid();
        Assert.Equal("privacy_export", await _h.ScalarAsync<string>("select document_type from hrm.employee_documents where id = $1 and employment_id = $2", Ct, entry, subject));

        var pdf = await _h.GetAsync(r.Hr, $"/api/doc/attachments/{files[0]}/content", Ct);
        Assert.True(pdf.Status == HttpStatusCode.OK, pdf.Body);
        Assert.StartsWith("%PDF", pdf.Body, StringComparison.Ordinal);
        // The full copy is the person's own (review finding 1): neither the HR administrator who made it nor another one may read it; the person does.
        var secondHr = await _h.UserAsync(Ct, null, "hr_admin");
        foreach (var hr in new[] { r.Hr, secondHr, r.O.Approver })
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(hr, $"/api/doc/attachments/{files[1]}/content", Ct)).Status);
        }

        var json = await _h.GetAsync(subjectUser, $"/api/doc/attachments/{files[1]}/content", Ct);
        Assert.True(json.Status == HttpStatusCode.OK, json.Body);
        var copy = JsonDocument.Parse(json.Body).RootElement;
        Assert.Equal("erp.privacy_export.v1", copy.GetProperty("format").GetString());
        var modules = copy.GetProperty("modules").EnumerateArray().ToDictionary(m => m.GetProperty("module").GetString()!, m => m.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("table").GetString()!));

        // Data from each module: the kernel's user account and the HR person, contact, employment, pay and payment account; the account number decrypted for the subject
        // and its lookup code left out.
        Assert.Contains("kernel", modules.Keys);
        Assert.Contains("hrm", modules.Keys);
        Assert.Equal(subjectUser, modules["kernel"]["iam.users"].GetProperty("rows")[0].GetProperty("id").GetGuid());
        Assert.Equal(person, modules["hrm"]["hrm.persons"].GetProperty("rows")[0].GetProperty("id").GetGuid());
        Assert.Contains("0300-1110001", modules["hrm"]["hrm.person_contacts"].GetRawText(), StringComparison.Ordinal);
        Assert.True(modules["hrm"].ContainsKey("hrm.employments") && modules["hrm"].ContainsKey("hrm.compensation_assignments"));
        var account = modules["hrm"]["hrm.employee_bank_accounts"];
        Assert.StartsWith("PK", account.GetProperty("rows")[0].GetProperty("iban").GetString(), StringComparison.Ordinal);
        Assert.Equal("privacy.withheld.lookup_code", account.GetProperty("withheld").GetProperty("iban_hmac").GetString());
        Assert.False(account.GetProperty("rows")[0].TryGetProperty("iban_hmac", out _));
        // The day's explanation is in the copy as the application reads it: the full keys and values, not the stored compact form (S1.52b, CR-130 c).
        var explanation = Assert.Single(modules["hrm"]["hrm.attendance_days"].GetProperty("rows").EnumerateArray()).GetProperty("explanation");
        Assert.StartsWith("hrm.att.explain.", explanation.GetProperty("key").GetString(), StringComparison.Ordinal);
        Assert.False(explanation.TryGetProperty("v", out _));

        // Withheld with the reason: a relative's classed values (their identifier, never decrypted), who wrote each row (the HR administrator's user), lookup codes.
        var relatives = modules["hrm"]["hrm.person_relations"];
        Assert.Equal("privacy.withheld.other_person", relatives.GetProperty("withheld").GetProperty("identifier").GetString());
        Assert.False(relatives.GetProperty("rows")[0].TryGetProperty("identifier", out _));
        Assert.DoesNotContain("9876543", json.Body, StringComparison.Ordinal);
        Assert.Equal("privacy.withheld.other_person", modules["hrm"]["hrm.persons"].GetProperty("withheld").GetProperty("created_by").GetString());
        Assert.DoesNotContain(r.Hr.ToString(), json.Body, StringComparison.OrdinalIgnoreCase);

        // Nobody else's data: the other employee's person, employment, user and contact appear nowhere in the copy.
        foreach (var foreign in new[] { otherPerson.ToString(), other.ToString(), otherUser.ToString(), "0300-2220002" })
        {
            Assert.DoesNotContain(foreign, json.Body, StringComparison.OrdinalIgnoreCase);
        }

        // Expired: the job destroys both files and marks the entry removed and the request expired.
        await _h.ExecAsync("update hrm.privacy_requests set expires_on = $1 where id = $2", Ct, r.Today.AddDays(-1), request);
        await RunJobAsync();
        Assert.Equal("expired", await StatusAsync(request));
        Assert.Equal("removed", await _h.ScalarAsync<string>("select status from hrm.employee_documents where id = $1", Ct, entry));
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from doc.files where id = any($1) and status = 'deleted'", Ct, files.ToArray()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"/api/doc/attachments/{files[1]}/content", Ct)).Status); // destroyed
    }

    [Fact]
    public async Task FR_HRM_EMP_19_FR_XM_32_an_employee_asks_for_a_portable_copy_of_their_own_data_hr_approves_it_and_only_the_employee_reads_it()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (employment, user) = await r.HireAsync(r.LastMonth.AddYears(-1), 50_000m);
        var (_, otherUser) = await r.HireAsync(r.LastMonth.AddYears(-1), 60_000m);
        var person = await PersonOfAsync(employment);
        const string Own = "/api/hrm/me/data-export";

        // A reason is required; a person with no sign-in link to an employment, and a holder without the permission, get nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, Own, new { language = "en" }, Ct)).Status);
        var stranger = await _h.UserAsync(Ct, null, "line_manager");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(stranger, Own, new { reason = "TEST mine" }, Ct)).Status);

        await _h.ExecAsync("""
            insert into hrm.kiosk_pins (id, employment_id, pin_hash, hash_algorithm, set_at, set_via, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, 'TEST-PIN-HASH', 'argon2id-v1', now(), 'own_page', now(), $2, now(), $2)
            """, Ct, employment, r.Hr);
        var asked = await _h.PostAsync(user, Own, new { reason = "TEST portability of my data", language = "en" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(person, await _h.ScalarAsync<Guid>("select person_id from hrm.privacy_requests where id = $1", Ct, request)); // the person is the caller's, never an input
        Assert.Equal("access", await _h.ScalarAsync<string>("select kind from hrm.privacy_requests where id = $1", Ct, request));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, Own, new { reason = "TEST again" }, Ct)).Status); // one waiting request per person

        // Nobody approves their own request; HR decides and prepares the copy.
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync("hrm.privacy_request", request, user)).Status);
        var decided = await r.DecideAsync("hrm.privacy_request", request, r.O.Approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        var json = done.Json.GetProperty("files").EnumerateArray().Select(f => f.GetGuid()).Last();

        // The portable copy is the employee's own: they read it, a colleague does not.
        var mine = await _h.GetAsync(user, $"/api/doc/attachments/{json}/content", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal("erp.privacy_export.v1", JsonDocument.Parse(mine.Body).RootElement.GetProperty("format").GetString());
        Assert.Contains("hrm.kiosk_pins", mine.Body, StringComparison.Ordinal); // G21 (R-3409): that a PIN was chosen and when, never the kept value
        Assert.DoesNotContain("TEST-PIN-HASH", mine.Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(otherUser, $"/api/doc/attachments/{json}/content", Ct)).Status);

        // S1.89b (R-2716): their page lists the request with both files, and nobody else's page does; HR's reading right opens no such list of a colleague.
        var list = await _h.GetAsync(user, Own, Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var row = Assert.Single(list.Json.GetProperty("items").EnumerateArray());
        Assert.Equal("completed", row.GetProperty("status").GetString());
        Assert.Equal(json, row.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("kind").GetString() == "data").GetProperty("id").GetGuid());
        var summary = row.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("kind").GetString() == "summary").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, $"/api/doc/attachments/{summary}/content", Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(otherUser, Own, Ct)).Json.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain(request.ToString(), (await _h.GetAsync(r.Hr, Own, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(stranger, Own, Ct)).Status);
        await _h.ExecAsync("update hrm.privacy_requests set status = 'expired' where id = $1", Ct, request);
        Assert.Equal(0, (await _h.GetAsync(user, Own, Ct)).Json.GetProperty("items")[0].GetProperty("files").GetArrayLength()); // a copy that is gone is not offered
    }

    [Fact]
    public async Task S189b_FR_ADM_SEC_06_the_preview_says_beforehand_what_a_request_or_its_completion_would_be_refused_for()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-1), 50_000m);
        var person = await PersonOfAsync(e);
        var before = await _h.PostAsync(r.Hr, "/api/hrm/privacy/preview", new { personId = person }, Ct);
        Assert.True(before.Status == HttpStatusCode.OK, before.Body);
        Assert.True(before.Json.GetProperty("hasUser").GetBoolean());
        Assert.Equal(0, before.Json.GetProperty("waiting").GetArrayLength());
        Assert.Equal(["account", "audit_values"], before.Json.GetProperty("withIdentity").EnumerateArray().Select(c => c.GetString()!).Order(StringComparer.Ordinal));

        var request = await AskAsync(r, new { kind = "access", personId = person, reason = "TEST copy" });
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, e);
        var after = (await _h.PostAsync(r.Hr, "/api/hrm/privacy/preview", new { personId = person }, Ct)).Json;
        Assert.False(after.GetProperty("hasUser").GetBoolean()); // completing the copy would answer errors.hrm.privacy.no_user
        var waiting = Assert.Single(after.GetProperty("waiting").EnumerateArray());
        Assert.Equal(request, waiting.GetProperty("id").GetGuid());
        Assert.Equal("access", waiting.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task GHR_05_FR_XM_05_an_erasure_of_a_person_with_payroll_history_anonymises_what_is_allowed_refuses_what_retention_keeps_with_the_reason_and_never_erases_pay()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var (e, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var person = await PersonOfAsync(e);
        await ContactAsync(r, person, "0300-3330003");

        // An ID card in force: its PDF prints the name (review S1.73a M3); the row is a kept employment record, the file goes with the identity.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, "/api/cfg/settings/hrm.idcard.verify_base_url", new { layer = "tenant", value = "https://hr.example.test", reason = "test" }, Ct)).Status);
        var issued = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/id-cards", new { language = "en" }, Ct);
        Assert.True(issued.Status == HttpStatusCode.Created, issued.Body);
        var card = issued.Json.GetProperty("id").GetGuid();
        var cardFile = await _h.ScalarAsync<Guid>("select file_id from hrm.id_cards where id = $1", Ct, card);

        // A duplicate record of the same human, merged into the person (FR-HRM-EMP-18): it is the same person's data (review finding 5).
        var duplicate = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        await ContactAsync(r, duplicate, "0300-3330009");
        await _h.ExecAsync("update hrm.persons set merged_into_person_id = $1 where id = $2", Ct, person, duplicate);

        // Payroll history: the leaver's final settlement run calculated through the real engine (pay results and lines).
        var separation = await r.SeparationAsync(e, "retirement", r.LastMonth, 0, r.LastMonth.AddDays(9), completed: true);
        var settlement = await r.OpenAsync(separation);
        await r.CalculateAsync(settlement);
        await r.CalculateRunAsync(await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, settlement));
        var results = await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where employment_id = $1", Ct, e);
        Assert.True(results > 0);
        var lines = await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where employment_id = $1", Ct, e);
        await LeftAsync(e, 400, r); // the employment ended 400 days ago

        // Nothing set: nothing is ever erased, and the reason says so.
        var unset = await _h.PostAsync(r.Hr, "/api/hrm/privacy/preview", new { personId = person }, Ct);
        Assert.True(unset.Status == HttpStatusCode.OK, unset.Body);
        var unsetItems = unset.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("category").GetString()!);
        Assert.Equal("privacy.refused.retention_not_set", unsetItems["contact"].GetProperty("reason").GetString());
        Assert.Equal("privacy.refused.retention_not_set", unsetItems["identity"].GetProperty("reason").GetString());
        Assert.Equal("privacy.blocked.active_user", unsetItems["account"].GetProperty("reason").GetString()); // the kernel's own reason comes first
        var refused = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten" }, Ct);
        Assert.True(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("errors.hrm.privacy.nothing_allowed", StringComparison.Ordinal), refused.Body);

        // TEST ONLY periods: contact data 6 months, payroll records 120 months.
        await PeriodsAsync(r, ("contact", 6), ("identity", 6), ("payroll", 120), ("employment", 6), ("time", 6));
        var request = await AskAsync(r, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten" });
        var plan = JsonDocument.Parse(await _h.ScalarAsync<string>("select plan::text from hrm.privacy_requests where id = $1", Ct, request)).RootElement
            .GetProperty("subjects")[0].GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("category").GetString()!);
        Assert.Equal("allowed", plan["contact"].GetProperty("outcome").GetString());
        Assert.Equal("refused", plan["identity"].GetProperty("outcome").GetString());
        Assert.Equal("privacy.refused.kept_records_retention", plan["identity"].GetProperty("reason").GetString());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (plan["identity"].GetProperty("until").ValueKind, plan["identity"].GetProperty("retainUntil").ValueKind)); // S1.93 (R-2844): not which records, nor until when
        Assert.Equal("kept", plan["payroll"].GetProperty("outcome").GetString());
        Assert.Equal("privacy.keep.payroll", plan["payroll"].GetProperty("reason").GetString());
        Assert.Contains("privacy.warning.retention_unvalidated", plan["contact"].GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal("privacy.blocked.active_user", plan["account"].GetProperty("reason").GetString());

        var decided = await r.DecideAsync("hrm.erasure_approval", request, r.O.Approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);

        // A legal hold placed after the approval stops it at completion (the plan is worked out again on the day); completing twice is refused.
        var hold = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.employments', $3, 'TEST evidence.pdf', 'application/pdf', 10, 'x', 'tenants/x/files/held', 1, true, 'clean', true, 'TEST dispute', 1, now(), $4, now(), $4, 1)
            """, Ct, hold, r.Company, e, BaselineSeed.SystemUserId);
        var stopped = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(stopped.Status == HttpStatusCode.OK, stopped.Body);
        Assert.Contains("privacy.refused.legal_hold", stopped.Body, StringComparison.Ordinal);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, person));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct)).Status);

        // The hold released, a new request erases the contact details of the person and of the merged record.
        await _h.ExecAsync("update doc.files set legal_hold = false where id = $1", Ct, hold);
        var again = await AskAsync(r, new { kind = "erasure", personId = person, reason = "TEST hold released" });
        Assert.True((await r.DecideAsync("hrm.erasure_approval", again, r.O.Approver)).Status == HttpStatusCode.OK);
        var done = await _h.PostAsync(r.Hr, $"{Requests}/{again}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = any($1)", Ct, new[] { person, duplicate }));
        Assert.NotEqual("Erased", await _h.ScalarAsync<string>("select first_name from hrm.persons where id = $1", Ct, person));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.person_contacts' and action = 'delete' and changes::text not like '%0300-3330003%'", Ct) >= 1);

        // Payroll's period ended too (TEST change) and the user can no longer sign in: the identity is anonymised, the person's audit key destroyed, the account
        // anonymised; the pay results and lines are all still there (append-only, FR-XM-05), now about an anonymous person.
        await PeriodsAsync(r, ("payroll", 6));

        // While the user can still sign in, the whole identity group waits (review finding 4): never the person without the account that names them.
        var waiting = await _h.PostAsync(r.Hr, "/api/hrm/privacy/preview", new { personId = person, categories = IdentityOnly }, Ct);
        Assert.All(waiting.Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("category").GetString() is "identity" or "account" or "audit_values"),
            i => Assert.Equal("privacy.blocked.active_user", i.GetProperty("reason").GetString()));
        await _h.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, user);
        await _h.ExecAsync("""
            insert into hrm.kiosk_pins (id, employment_id, pin_hash, hash_algorithm, set_at, set_via, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, 'TEST-PIN-HASH', 'argon2id-v1', now(), 'own_page', now(), $2, now(), $2)
            """, Ct, e, r.Hr);
        var identity = await AskAsync(r, new { kind = "erasure", personId = person, reason = "TEST retention ended", categories = IdentityOnly });
        Assert.True((await r.DecideAsync("hrm.erasure_approval", identity, r.O.Approver)).Status == HttpStatusCode.OK);
        var anonymised = await _h.PostAsync(r.Hr, $"{Requests}/{identity}/complete", new { }, Ct);
        Assert.True(anonymised.Status == HttpStatusCode.OK, anonymised.Body);
        Assert.Equal("Erased", await _h.ScalarAsync<string>("select first_name from hrm.persons where id = $1 and anonymised_at is not null and last_name is null", Ct, person));
        Assert.Equal(101, await _h.ScalarAsync<int>("select coalesce(extract(month from date_of_birth) * 100 + extract(day from date_of_birth), 101)::int from hrm.persons where id = $1", Ct, person)); // the year only
        Assert.True(await _h.ScalarAsync<bool>("select destroyed_at is not null from aud.subject_keys where person_id = $1", Ct, person));
        Assert.Equal("Erased", await _h.ScalarAsync<string>("select first_name from hrm.persons where id = $1 and anonymised_at is not null", Ct, duplicate)); // the merged record too
        Assert.StartsWith("erased-", await _h.ScalarAsync<string>("select username from iam.users where id = $1", Ct, user), StringComparison.Ordinal);
        Assert.Equal("Erased", await _h.ScalarAsync<string>("select account_title from hrm.employee_bank_accounts where employment_id = $1 limit 1", Ct, e));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.kiosk_pins where employment_id = $1", Ct, e)); // G21 (R-3409)
        Assert.Equal(results, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where employment_id = $1", Ct, e));
        Assert.Equal(lines, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where employment_id = $1", Ct, e));

        // The card's PDF is destroyed with the identity and the card in force is revoked; its row stays as a record of the employment (review S1.73a M3, GHR-05, FR-HRM-PRV-04).
        Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, cardFile));
        Assert.Equal("revoked", await _h.ScalarAsync<string>("select status from hrm.id_cards where id = $1", Ct, card));
        Assert.Equal("system:identity_erased", await _h.ScalarAsync<string>("select end_reason from hrm.id_cards where id = $1", Ct, card));
        var outcome = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1", Ct, identity)).RootElement.GetProperty("subjects")[0];
        Assert.Contains(outcome.GetProperty("done").EnumerateArray(), d => d.GetProperty("category").GetString() == "audit_values" && d.GetProperty("deleted").GetInt32() >= 1);
    }

    [Fact]
    public async Task FR_HRM_PRV_04_KRN_DOC_04_a_retention_run_waits_for_approval_or_erases_per_setting_a_legal_hold_stops_it_and_each_run_is_audited()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (left, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 30_000m);
        var (held, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 30_000m);
        var (current, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 30_000m);
        var people = new Dictionary<Guid, Guid>();
        foreach (var e in new[] { left, held, current })
        {
            people[e] = await PersonOfAsync(e);
            await ContactAsync(r, people[e], "0300-" + Random.Shared.Next(1000000, 9999999));
        }

        await LeftAsync(left, 400, r);
        await LeftAsync(held, 400, r);

        // A file of the held leaver is under legal hold (KRN-DOC-04).
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.employments', $3, 'TEST evidence.pdf', 'application/pdf', 10, 'x', 'tenants/x/files/held', 1, true, 'clean', true, 'TEST dispute', 1, now(), $4, now(), $4, 1)
            """, Ct, Guid.CreateVersion7(), r.Company, held, BaselineSeed.SystemUserId);
        await PeriodsAsync(r, ("contact", 6), ("payroll", 120));

        // Mode approval (the default): the run lists the leaver for approval and changes nothing yet; the held leaver and the current employee are not due.
        await RunJobAsync();
        var run = await _h.ScalarAsync<Guid>("select id from hrm.privacy_requests where company_id = $1 and kind = 'retention' order by created_at desc limit 1", Ct, r.Company);
        Assert.Equal("submitted", await StatusAsync(run));
        var subjects = await _h.ScalarAsync<string>("select plan::text from hrm.privacy_requests where id = $1", Ct, run);
        Assert.Contains(people[left].ToString(), subjects, StringComparison.Ordinal);
        Assert.DoesNotContain(people[held].ToString(), subjects, StringComparison.Ordinal);
        Assert.DoesNotContain(people[current].ToString(), subjects, StringComparison.Ordinal);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[left]));

        // Approved by an HR administrator, the next run erases it; the held leaver and the employee keep their data.
        Assert.True((await r.DecideAsync("hrm.erasure_approval", run, r.O.Approver)).Status == HttpStatusCode.OK);
        await RunJobAsync();
        Assert.Equal("completed", await StatusAsync(run));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[left]));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[held]));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[current]));

        // Automatic (a change held for a second person): a new leaver is erased by the run itself, which records a completed run; still never past the hold.
        await r.SettingAsync("hrm.privacy.retention.mode", "automatic");
        var (later, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 30_000m);
        people[later] = await PersonOfAsync(later);
        await ContactAsync(r, people[later], "0300-4440004");
        await LeftAsync(later, 400, r);
        await RunJobAsync();
        var automatic = await _h.ScalarAsync<Guid>("select id from hrm.privacy_requests where company_id = $1 and kind = 'retention' and id <> $2 order by created_at desc limit 1", Ct, r.Company, run);
        Assert.Equal("completed", await StatusAsync(automatic));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[later]));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, people[held]));

        // Audited: the runs are in the job log, the requests in the change log, each deleted contact in the change log.
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.privacy_requests' and entity_id = any($1)", Ct, new[] { run, automatic }) >= 3);
        Assert.True(await _h.ScalarAsync<long>("""
            select count(*) from job.run_logs l join job.runs x on x.id = l.run_id join job.definitions d on d.id = x.definition_id
            where d.code = 'hrm.retention_purge' and l.message like '%retention runs raised%'
            """, Ct) >= 3);
    }

    [Fact]
    public async Task FR_HRM_PRV_04_review_finding_3_a_run_finds_the_leaver_who_is_due_behind_older_leavers_with_nothing_due()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (older, _) = await r.HireAsync(r.LastMonth.AddYears(-5), 30_000m); // no contact details and an identity whose payroll period still runs: nothing due
        var (due, _) = await r.HireAsync(r.LastMonth.AddYears(-5), 30_000m);
        var duePerson = await PersonOfAsync(due);
        await ContactAsync(r, duePerson, "0300-6660006");
        await LeftAsync(older, 800, r);
        await LeftAsync(due, 400, r);
        await PeriodsAsync(r, ("contact", 6), ("payroll", 120));

        Erp.Hrm.Infrastructure.Privacy.RetentionPurgeJob.Batch = 1; // one place per run: the older leaver must not take it
        try
        {
            await RunJobAsync();
        }
        finally
        {
            Erp.Hrm.Infrastructure.Privacy.RetentionPurgeJob.Batch = 200;
        }

        var plan = await _h.ScalarAsync<string>("select plan::text from hrm.privacy_requests where company_id = $1 and kind = 'retention' order by created_at desc limit 1", Ct, r.Company);
        Assert.Contains(duePerson.ToString(), plan, StringComparison.Ordinal);
        Assert.DoesNotContain((await PersonOfAsync(older)).ToString(), plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GHR_05_a_correction_goes_through_the_self_service_change_route_and_keeps_the_value_it_replaced()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (e, user) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        var contact = await ContactAsync(r, await PersonOfAsync(e), "0300-5550005");
        var changed = await _h.PostAsync(user, "/api/hrm/me/change-requests", new { kind = "contact", entityId = contact, proposed = new { kind = "mobile", value = "0300-5550006", isPrimary = true } }, Ct);
        Assert.True(changed.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, changed.Body);
        var snapshot = await _h.ScalarAsync<string>("select current_snapshot::text from hrm.change_requests where employment_id = $1 order by created_at desc limit 1", Ct, e);
        Assert.Contains("0300-5550005", snapshot, StringComparison.Ordinal);
    }
}
