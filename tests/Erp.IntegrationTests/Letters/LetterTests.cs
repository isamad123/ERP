using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;

namespace Erp.IntegrationTests.Letters;

/// <summary>
/// Letters (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08, FR-XM-05, -06, -32) through the real API, the real template service and Chromium, the real attachment API,
/// the real approval engine and a real PostgreSQL. The letter templates are the product samples seeded at provisioning.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LetterTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Letters = "/api/hrm/letters";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    /// <summary>The user and the fields the salary certificate had before a test made it state the salary.</summary>
    private (Guid User, string[] Fields)? _certificateBefore;

    /// <summary>The letter types are the whole class's: a changed one is put back, else a later test is refused its letter (the order of the tests is not ours).</summary>
    public async ValueTask DisposeAsync()
    {
        if (_certificateBefore is { } before)
        {
            await SetCertificateFieldsAsync(before.User, before.Fields);
        }
    }

    /// <summary>Lets the salary certificate state the salary until the test ends.</summary>
    private async Task StateSalaryAsync(Guid hr)
    {
        var types = await _h.GetAsync(hr, "/api/hrm/letter-types", Ct);
        var type = types.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "salary_certificate");
        _certificateBefore = (hr, [.. type.GetProperty("fields").EnumerateArray().Select(x => x.GetString()!)]);
        Assert.DoesNotContain(TestLetterSalarySource.Path, _certificateBefore.Value.Fields);
        await SetCertificateFieldsAsync(hr, ["company.name", "employee.full_name", "employee.employee_no", "employee.designation", TestLetterSalarySource.Path]);
    }

    private async Task SetCertificateFieldsAsync(Guid hr, string[] fields)
    {
        var set = await _h.PutAsync(hr, "/api/hrm/letter-types/salary_certificate", new { fields, rowVersion = await TypeVersionAsync(hr, "salary_certificate") }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Approver, Guid Employment, Guid User);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, user) = await o.HireAsync("employee");
        return new Rig(o, hr, approver, employment, user);
    }

    private async Task<JsonElement> DraftAsync(Rig r, string type, string? language = null, Guid? source = null, Guid? as_ = null)
    {
        var made = await _h.PostAsync(as_ ?? r.Hr, Letters, new { employmentId = r.Employment, letterType = type, language, sourceEventId = source }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private async Task<JsonElement> GetAsync(Guid user, Guid id)
    {
        var got = await _h.GetAsync(user, $"{Letters}/{id}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json.GetProperty("letter");
    }

    private async Task<JsonElement> IssueAsync(Guid user, JsonElement letter)
    {
        var issued = await _h.PostAsync(user, $"{Letters}/{letter.GetProperty("id").GetGuid()}/issue", new { rowVersion = letter.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(issued.Status == HttpStatusCode.OK, issued.Body);
        return issued.Json;
    }

    [Fact]
    public async Task R2600_FR_HRM_DOC_08_FR_KRN_IAM_12_a_right_over_letters_or_salaries_of_another_company_opens_no_letter_here()
    {
        var r = await SetUpAsync();
        var id = (await DraftAsync(r, "confirmation")).GetProperty("id").GetGuid();
        var reader = await _h.UserAsync(Ct);
        await _h.GiveAsync(reader, null, Ct, "hrm.employee_letters.read", "hrm.employments.read");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, $"{Letters}/{id}", Ct)).Status); // a draft is for HR
        await _h.GiveElsewhereAsync(reader, "hr_admin", Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, $"{Letters}/{id}", Ct)).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(reader, $"{Letters}?employmentId={r.Employment}", Ct)).Body, StringComparison.Ordinal);

        // A letter that names a salary needs the salary right for this person.
        await _h.ExecAsync("update hrm.employee_letters set contains_salary = true where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
        await _h.GiveElsewhereAsync(r.Hr, "payroll_manager", Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
        await _h.AssignAsync(r.Hr, await _h.RoleIdAsync("payroll_manager", Ct), r.Org.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
    }

    [Fact]
    public async Task FR_KRN_DOC_07_S174c_review_M1_a_document_of_a_letter_not_yet_issued_says_draft()
    {
        var r = await SetUpAsync();
        var draft = await DraftAsync(r, "confirmation");
        var id = draft.GetProperty("id").GetGuid();
        var both = await _h.UserAsync(Ct, null, "hr_admin", "tenant_admin");
        var template = await _h.ScalarAsync<Guid>("select id from doc.templates where code = 'letter_confirmation' and language = 'en' and company_id is null", Ct);
        var made = await _h.PostAsync(both, "/api/doc/templates/generate", new { templateId = template, ownerId = id }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select mark from doc.generated_documents where id = $1", Ct, made.Json.GetProperty("id").GetGuid()));
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_letter_that_was_sent_back_is_ended_by_a_cancel()
    {
        var r = await SetUpAsync();
        var draft = await DraftAsync(r, "confirmation", "en");
        var id = draft.GetProperty("id").GetGuid();
        var sent = await _h.PostAsync(r.Hr, $"{Letters}/{id}/submit", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, r.Approver, sent.Json.GetProperty("workflowInstanceId").GetGuid(), Ct);
        Assert.Equal("cancelled", (await GetAsync(r.Hr, id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task S124b_FR_HRM_DOC_05_an_Urdu_confirmation_letter_is_approved_by_another_HR_user_issued_with_a_gap_free_number_stored_as_PDF_told_to_the_employee_and_acknowledged()
    {
        var r = await SetUpAsync();
        var draft = await DraftAsync(r, "confirmation", "ur");
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Equal("ur", draft.GetProperty("language").GetString());
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("letterNo").ValueKind);
        var id = draft.GetProperty("id").GetGuid();

        // A letter that needs approval is not issued straight from the draft; the employee does not see a draft.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{Letters}/{id}/issue", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Letters}/{id}", Ct)).Status);

        var submitted = await _h.PostAsync(r.Hr, $"{Letters}/{id}/submit", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, submitted.Json.GetProperty("workflowInstanceId").GetGuid());

        // The requester cannot approve (FR-XM-32); another HR administrator can.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(r.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var letter = await GetAsync(r.Hr, id);
        Assert.Equal("approved", letter.GetProperty("status").GetString());

        // The PDF can be previewed before issue; issuing gives the next number and stores the PDF against the letter.
        var issued = await IssueAsync(r.Hr, letter);
        Assert.Equal("issued", issued.GetProperty("status").GetString());
        var number = issued.GetProperty("letterNo").GetString()!;
        // HR finds the stored document's id on the letter, which printing needs (re-check of review S1.74 part c2, R3).
        var detail = await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct);
        Assert.Equal(await _h.ScalarAsync<Guid>("select id from doc.generated_documents where owner_id = $1 order by created_at desc, id desc limit 1", Ct, id), detail.Json.GetProperty("generatedDocumentId").GetGuid());
        Assert.Matches(@"^LTR-\d{4}-\d{5}$", number);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from doc.generated_documents where owner_type = 'hrm.employee_letters' and owner_id = $1", Ct, id));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.letter.issued' and aggregate_id = $1", Ct, id));
        Assert.NotEqual(JsonValueKind.Null, issued.GetProperty("emailedAt").ValueKind);

        // The employee now sees it, accepts it with the time recorded, and nobody else may accept it.
        var mine = await _h.GetAsync(r.User, $"{Letters}?toAcknowledge=true", Ct);
        Assert.Contains(id.ToString(), mine.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Hr, $"{Letters}/{id}/acknowledge", new { rowVersion = issued.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var accepted = await _h.PostAsync(r.User, $"{Letters}/{id}/acknowledge", new { rowVersion = issued.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal("acknowledged", accepted.Json.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, accepted.Json.GetProperty("acknowledgedAt").ValueKind);

        // An issued letter is never changed (FR-XM-05): the database refuses it.
        await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.employee_letters set data = '{}'::jsonb where id = $1", Ct, id));

        // Cancelling keeps the number as void and the reissue is a new draft pointing back.
        var cancelled = await _h.PostAsync(r.Hr, $"{Letters}/{id}/cancel", new { reason = "wrong date", reissue = true, rowVersion = accepted.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal("cancelled", cancelled.Json.GetProperty("cancelled").GetProperty("status").GetString());
        Assert.Equal(number, cancelled.Json.GetProperty("cancelled").GetProperty("letterNo").GetString());
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from cfg.numbering_voids v join cfg.numbering_schemes s on s.id = v.scheme_id where v.number = $1 and s.company_id = $2", Ct, number, r.Org.Company));
        var again = cancelled.Json.GetProperty("reissued");
        Assert.Equal("draft", again.GetProperty("status").GetString());
        Assert.Equal(id, again.GetProperty("replacesLetterId").GetGuid());

        // The next letter gets the next number: numbers are never reused (FR-XM-06).
        var next = await IssueAsync(r.Hr, await DraftAsync(r, "experience"));
        Assert.NotEqual(number, next.GetProperty("letterNo").GetString());
    }

    [Fact]
    public async Task S124b_FR_HRM_DOC_07_an_experience_letter_marked_self_service_is_generated_at_once_and_another_type_is_routed_to_HR()
    {
        var r = await SetUpAsync();
        var made = await _h.PostAsync(r.User, $"{Letters}/requests", new { letterType = "experience", language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        Assert.Equal("issued", made.Json.GetProperty("status").GetString());
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Matches(@"^LTR-", made.Json.GetProperty("letterNo").GetString());
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from doc.generated_documents where owner_type = 'hrm.employee_letters' and owner_id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.User, $"{Letters}/{id}/preview", Ct)).Status);

        // A type that is not self-service is drafted for HR, who are told; the employee sees nothing yet.
        var routed = await _h.PostAsync(r.User, $"{Letters}/requests", new { letterType = "warning" }, Ct);
        Assert.Equal(HttpStatusCode.Created, routed.Status);
        Assert.Equal("draft", routed.Json.GetProperty("status").GetString());
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.letter.requested' and aggregate_id = $1", Ct, routed.Json.GetProperty("id").GetGuid()));
        Assert.DoesNotContain(routed.Json.GetProperty("id").GetString()!, (await _h.GetAsync(r.User, Letters, Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S124b_FR_HRM_DOC_08_a_letter_with_a_salary_field_is_made_and_opened_only_by_the_salary_right_and_the_view_is_in_the_access_log()
    {
        var r = await SetUpAsync();
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        await StateSalaryAsync(r.Hr);

        // HR without the salary right is refused; the type is not offered to an employee, and payroll sees it.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Hr, Letters, new { employmentId = r.Employment, letterType = "salary_certificate" }, Ct)).Status);
        Assert.DoesNotContain("salary_certificate", (await _h.GetAsync(r.User, "/api/hrm/letter-types", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("salary_certificate", (await _h.GetAsync(payroll, "/api/hrm/letter-types", Ct)).Body, StringComparison.Ordinal);

        var draft = (await _h.PostAsync(payroll, Letters, new { employmentId = r.Employment, letterType = "salary_certificate" }, Ct)).Json;
        Assert.True(draft.GetProperty("containsSalary").GetBoolean());
        var id = draft.GetProperty("id").GetGuid();
        var issued = await IssueAsync(payroll, draft);
        Assert.Equal("issued", issued.GetProperty("status").GetString());

        // Not listed and not opened for HR without the right; opened by payroll with the view in the access log.
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(r.Hr, Letters, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Letters}/{id}/preview", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(payroll, $"{Letters}/{id}", Ct)).Status);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.employee_letters' and entity_id = $1 and action = 'view'", Ct, id) >= 1);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    public async Task FR_HRM_MSEC_09_S176b_M4_a_letter_that_states_the_salary_opens_on_a_phone_only_after_the_password_is_proven_and_every_other_letter_at_once()
    {
        await Location.LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps
        var r = await SetUpAsync();
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        await StateSalaryAsync(r.Hr);
        var salary = (await IssueAsync(payroll, await DraftAsync(r, "salary_certificate", as_: payroll))).GetProperty("id").GetGuid();
        var plain = (await _h.PostAsync(r.User, $"{Letters}/requests", new { letterType = "experience", language = "en" }, Ct)).Json.GetProperty("id").GetGuid();

        var (device, session, now) = (Guid.CreateVersion7(), Guid.CreateVersion7(), _h.Clock.UtcNow);
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, device, r.User, "h-" + Guid.NewGuid().ToString("N"), now);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, r.User, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        using var phone = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), fx.SessionToken(_h.Code, r.User, session, device));
        async Task<(HttpStatusCode Status, string Body)> ReadAsync(string path)
        {
            using var response = await phone.GetAsync(new Uri(path, UriKind.Relative), Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        string[] Doors(Guid id) => [$"{Letters}/{id}", $"{Letters}/{id}/preview", $"/api/doc/attachments?ownerType=hrm.employee_letters&ownerId={id}"];
        foreach (var path in Doors(salary))
        {
            var refused = await ReadAsync(path);
            Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("errors.iam.step_up.required", StringComparison.Ordinal), path + ": " + refused.Body);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.User, path, Ct)).Status); // the same person in a browser
        }

        Assert.All(await Task.WhenAll(Doors(plain).Select(ReadAsync)), a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync($"{Letters}/{Guid.NewGuid()}")).Status); // no gate for what is not there: the answer says nothing

        // The customer's own page template prints into the answer itself: the same letter, the same gate (review N6), also when the template names no salary field.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var template = await _h.PostAsync(admin, "/api/doc/templates", new
        {
            code = "own_page_" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Own page" }, kind = "letter", entityType = "hrm.employee_letters", language = "en", outputFormat = "html",
            body = "<p>{{ employee.full_name }}</p>",
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);
        var templateId = template.Json.GetProperty("id").GetGuid();
        var version = (await _h.GetAsync(admin, $"/api/doc/templates/{templateId}/versions", Ct)).Json.EnumerateArray().Single();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/doc/templates/versions/{version.GetProperty("id").GetGuid()}/activate", new { rowVersion = version.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        async Task<(HttpStatusCode Status, string Body)> PrintAsync(Guid id)
        {
            using var response = await phone.PostAsJsonAsync("/api/doc/templates/generate", new { templateId, ownerId = id }, Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        var page = await PrintAsync(salary);
        Assert.True(page.Status == HttpStatusCode.Forbidden && page.Body.Contains("errors.iam.step_up.required", StringComparison.Ordinal), page.Body);
        page = await PrintAsync(plain);
        Assert.True(page.Status == HttpStatusCode.Created && page.Body.Contains("content", StringComparison.Ordinal), page.Body);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.User, "/api/doc/templates/generate", new { templateId, ownerId = salary }, Ct)).Status); // a browser

        await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, session, now);
        page = await PrintAsync(salary);
        Assert.True(page.Status == HttpStatusCode.Created, page.Body);
        Assert.All(await Task.WhenAll(Doors(salary).Select(ReadAsync)), a => Assert.Equal(HttpStatusCode.OK, a.Status));
    }

    private async Task<long> TypeVersionAsync(Guid user, string code)
    {
        var types = await _h.GetAsync(user, "/api/hrm/letter-types", Ct);
        return types.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code).GetProperty("rowVersion").GetInt64();
    }

    [Fact]
    public async Task S124b_FR_HRM_DOC_04_the_merge_values_are_frozen_in_the_draft_an_employment_event_proposes_its_letter_and_another_company_sees_nothing()
    {
        var r = await SetUpAsync();
        var hireEvent = await _h.ScalarAsync<Guid>("select id from hrm.employment_events where employment_id = $1 order by created_at limit 1", Ct, r.Employment);
        var kind = await _h.ScalarAsync<string>("select kind from hrm.employment_events where id = $1", Ct, hireEvent);
        var set = await _h.PutAsync(r.Hr, "/api/hrm/letter-types/offer", new { eventKinds = new[] { kind }, rowVersion = await TypeVersionAsync(r.Hr, "offer") }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var proposed = await _h.PostAsync(r.Hr, $"{Letters}/from-event/{hireEvent}", new { language = "en" }, Ct);
        Assert.True(proposed.Status == HttpStatusCode.Created, proposed.Body);
        var id = proposed.Json.GetProperty("id").GetGuid();
        Assert.Equal("employment_event", proposed.Json.GetProperty("sourceType").GetString());
        var detail = (await _h.GetAsync(r.Hr, $"{Letters}/{id}", Ct)).Json.GetProperty("data");
        Assert.Equal("Officer", detail.GetProperty("employee").GetProperty("designation").GetString());
        Assert.Equal(kind, detail.GetProperty("event").GetProperty("kind").GetString());

        // Another company's HR administrator sees nothing of it.
        var other = await _h.UserAsync(Ct);
        var elsewhere = await _h.CompanyAsync(Ct);
        await _h.AssignAsync(other, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Letters}/{id}", Ct)).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(other, Letters, Ct)).Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.Created, (await _h.PostAsync(other, Letters, new { employmentId = r.Employment, letterType = "experience" }, Ct)).Status);
    }

    [Fact]
    public async Task S124b_a_user_without_the_letter_permissions_is_refused_everywhere()
    {
        var r = await SetUpAsync();
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Letters, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, Letters, new { employmentId = r.Employment, letterType = "experience" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, $"{Letters}/requests", new { letterType = "experience" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, Letters, new { employmentId = r.Employment, letterType = "experience" }, Ct)).Status); // an employee does not draft
    }
}
