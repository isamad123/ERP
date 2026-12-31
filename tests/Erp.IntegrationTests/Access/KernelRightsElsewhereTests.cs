using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.84c (R-2600, R-2671 to R-2673; FR-KRN-IAM-12) with the real access engine: what the kernel keeps for a company is shown to, and changed by, the holder of the right for that company; the
/// holder of the same right for another company does not find it. What counts for all companies is shown to both.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class KernelRightsElsewhereTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private Guid _company;
    private Guid _here;
    private Guid _there;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _company = await _h.CompanyAsync(Ct);
        (_here, _there) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The same rights for the company of the records, and for another company.</summary>
    private async Task GiveBothAsync(params string[] permissions)
    {
        await _h.GiveAsync(_here, _company, Ct, permissions);
        await _h.GiveAsync(_there, await _h.CompanyAsync(Ct), Ct, permissions);
    }

    private async Task<Guid> RowAsync(string table, Guid company, Dictionary<string, object?> values) => (Guid)(await _h.RowAsync(table, company, values, Ct))["id"]!;

    private async Task ShownHereOnlyAsync(string path, Guid id)
    {
        var (here, there) = (await _h.GetAsync(_here, path, Ct), await _h.GetAsync(_there, path, Ct));
        Assert.True(here.Status == HttpStatusCode.OK && here.Body.Contains(id.ToString(), StringComparison.Ordinal), $"{path}: {here.Status} {here.Body}");
        Assert.False(there.Body.Contains(id.ToString(), StringComparison.Ordinal), $"{path}: {there.Status} {there.Body}");
    }

    [Fact]
    public async Task R2671_FR_ADM_OPS_10_a_report_schedule_is_managed_only_where_the_right_covers_its_company()
    {
        const string Base = "/api/itg/scheduled-reports";
        await GiveBothAsync("itg.report_schedules.manage", "itg.exports.run", "org.branches.read");
        var id = await RowAsync("itg.report_schedules", _company, new()
        {
            ["source"] = "org.branches", ["format"] = "csv", ["frequency"] = "daily", ["run_time"] = "08:00", ["time_zone"] = "Asia/Karachi", ["weekday"] = null, ["month_day"] = null,
            ["status"] = "active", ["recipients"] = new[] { _here }, ["paused_reason"] = null,
        });
        await _h.ExecAsync("""
            insert into itg.report_schedule_runs (id, schedule_id, recipient_user_id, due_at, status, error_key, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'failed', 'errors.access.forbidden', $4, $3, $4, $3)
            """, Ct, Guid.CreateVersion7(), id, _here, _h.Clock.UtcNow.AddHours(-1));

        await ShownHereOnlyAsync(Base, id);
        await ShownHereOnlyAsync($"{Base}/{id}", id);
        await ShownHereOnlyAsync($"{Base}/{id}/runs", id);
        await ShownHereOnlyAsync(Base + "/failures", id);
        object Body(string name) => new { name, source = "org.branches", format = "csv", companyId = _company, recipients = new[] { _here }, frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi", columns = new[] { "code" }, language = "en" };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(_there, Base, Body("There " + id.ToString("N")[..8]), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(_there, $"{Base}/{id}/pause", new { }, Ct)).Status);
        Assert.True((await _h.PutAsync(_there, $"{Base}/{id}", Body("There"), Ct)).Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_here, $"{Base}/{id}/pause", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(_there, $"{Base}/{id}/resume", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.DeleteAsync(_there, $"{Base}/{id}", Ct)).Status);
        Assert.Equal("paused", await _h.ScalarAsync<string>("select status from itg.report_schedules where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(_here, $"{Base}/{id}", Ct)).Status);
    }

    [Fact]
    public async Task R2673_FR_KRN_NTF_03_a_notification_rule_of_one_company_is_listed_only_there_and_one_for_all_companies_everywhere()
    {
        await GiveBothAsync("ntf.subscriptions.read");
        var values = new Dictionary<string, object?> { ["event_code"] = "org.unit_moved", ["condition"] = null, ["audience"] = JsonDocument.Parse("""{"roles":["hr_admin"]}"""), ["channels"] = new[] { "in_app" } };
        var one = await RowAsync("ntf.subscriptions", _company, new(values) { ["company_id"] = _company });
        var all = await RowAsync("ntf.subscriptions", _company, new(values) { ["company_id"] = null });
        await ShownHereOnlyAsync("/api/ntf/rules", one);
        Assert.Contains(all.ToString(), (await _h.GetAsync(_there, "/api/ntf/rules", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R2673_FR_KRN_IAM_15_a_finding_of_one_company_is_listed_only_there()
    {
        await GiveBothAsync("iam.sod.read");
        var rule = await RowAsync("iam.sod_rules", _company, new() { ["severity"] = "warn", ["scope"] = "user", ["valid_from"] = _h.Today, ["valid_to"] = null, ["name_i18n"] = JsonDocument.Parse("""{"en":"Test"}""") });
        var one = await RowAsync("iam.sod_findings", _company, new() { ["company_id"] = _company, ["rule_id"] = rule, ["kind"] = "assignment", ["outcome"] = "warned" });
        await ShownHereOnlyAsync("/api/iam/sod/findings?limit=500", one);
    }

    [Fact]
    public async Task R2600_FR_KRN_DOC_05_a_file_due_for_review_is_listed_and_held_only_where_the_right_covers_its_company()
    {
        await GiveBothAsync("doc.files.retention_review", "doc.files.legal_hold");
        var type = "t" + Guid.NewGuid().ToString("N")[..10];
        await RowAsync("doc.retention_rules", _company, new() { ["document_type"] = type, ["keep_months"] = 1, ["legal_minimum_months"] = null, ["action_after"] = "review" });
        // A file of the company itself: both read it, so only the right decides who is told that it is due (R-3526: a file nobody may read is on no list).
        await _h.GiveAsync(_here, _company, Ct, "org.companies.read");
        await _h.GiveAsync(_there, _company, Ct, "org.companies.read");
        var file = await RowAsync("doc.files", _company, new()
        {
            ["owner_type"] = "org.companies", ["owner_id"] = _company, ["is_sensitive"] = false, ["document_type"] = type, ["status"] = "clean", ["legal_hold"] = false, ["legal_hold_reason"] = null, ["retention_until"] = new DateOnly(2020, 1, 1), ["created_at"] = _h.Clock.UtcNow.AddYears(-5), ["archived_at"] = null,
        });
        await ShownHereOnlyAsync("/api/doc/attachments/retention-review", file);
        var closed = await RowAsync("doc.files", _company, new()
        {
            ["owner_type"] = "test.closed_records", ["document_type"] = type, ["status"] = "clean", ["legal_hold"] = false, ["legal_hold_reason"] = null, ["retention_until"] = new DateOnly(2020, 1, 1), ["created_at"] = _h.Clock.UtcNow.AddYears(-5), ["archived_at"] = null,
        });
        Assert.DoesNotContain(closed.ToString(), (await _h.GetAsync(_here, "/api/doc/attachments/retention-review", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(_there, $"/api/doc/attachments/{file}/legal-hold", new { hold = true, reason = "case" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, $"/api/doc/attachments/{file}/legal-hold", new { hold = true, reason = "case" }, Ct)).Status);

        // S1.97 (R-2947): a file held by hand leaves the review and stands on the list of holds of its company, with the reason, until it is released.
        await ShownHereOnlyAsync("/api/doc/attachments/legal-holds", file);
        Assert.DoesNotContain(file.ToString(), (await _h.GetAsync(_here, "/api/doc/attachments/retention-review", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, $"/api/doc/attachments/{file}/legal-hold", new { hold = false }, Ct)).Status);
        Assert.DoesNotContain(file.ToString(), (await _h.GetAsync(_here, "/api/doc/attachments/legal-holds", Ct)).Body, StringComparison.Ordinal);
        await ShownHereOnlyAsync("/api/doc/attachments/retention-review", file);
    }

    [Fact]
    public async Task G26_B115_FR_KRN_DOC_02_a_blocked_file_is_listed_only_where_the_right_covers_its_company()
    {
        await GiveBothAsync("doc.files.retention_review", "iam.self.manage");
        var file = await RowAsync("doc.files", _company, new() { ["owner_type"] = "test.records", ["document_type"] = null, ["status"] = "infected", ["is_sensitive"] = false, ["legal_hold"] = false, ["legal_hold_reason"] = null, ["retention_until"] = null, ["archived_at"] = null });
        await ShownHereOnlyAsync("/api/doc/attachments/blocked", file);
    }

    [Theory]
    [InlineData("hrm.cases:0197a000-0000-7000-8000-000000000001")]
    [InlineData("hrm.tax_declarations/0197a000-0000-7000-8000-000000000001/0197a000-0000-7000-8000-000000000002")]
    [InlineData("hrm.tasks/0197a000-0000-7000-8000-000000000001/submission/1")]
    [InlineData("Signed document")]
    [InlineData("audit archive (FR-KRN-AUD-05)")]
    public async Task R2947_FR_KRN_DOC_04_a_hold_the_product_set_for_a_record_is_never_named_in_the_list_of_holds(string reason)
    {
        await GiveBothAsync("doc.files.legal_hold");
        var file = await RowAsync("doc.files", _company, new() { ["document_type"] = null, ["status"] = "clean", ["legal_hold"] = true, ["legal_hold_reason"] = reason, ["retention_until"] = null, ["archived_at"] = null });
        var byHand = await RowAsync("doc.files", _company, new() { ["document_type"] = null, ["status"] = "clean", ["legal_hold"] = true, ["legal_hold_reason"] = "The court asked for it", ["retention_until"] = null, ["archived_at"] = null });
        var list = (await _h.GetAsync(_here, "/api/doc/attachments/legal-holds", Ct)).Body;
        Assert.DoesNotContain(file.ToString(), list, StringComparison.Ordinal);
        Assert.Contains(byHand.ToString(), list, StringComparison.Ordinal);

        // R-3094, FR-HRM-TFA-63: nobody releases it by hand; a person's hold stands beside it, is listed with the person's words only, and leaves the product's behind when it is released.
        var url = $"/api/doc/attachments/{file}/legal-hold";
        async Task RefusedAsync()
        {
            var refused = await _h.PutAsync(_here, url, new { hold = false }, Ct);
            Assert.True(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("errors.document.held_by_product", StringComparison.Ordinal), $"{refused.Status} {refused.Body}");
            Assert.Equal(reason, await _h.ScalarAsync<string>("select legal_hold_reason from doc.files where id = $1 and legal_hold", Ct, file));
        }

        await RefusedAsync();
        foreach (var words in new[] { "A dispute", "Another \u241E dispute" })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, url, new { hold = true, reason = words }, Ct)).Status);
        }

        var both = (await _h.GetAsync(_here, "/api/doc/attachments/legal-holds", Ct)).Json.EnumerateArray().Single(x => x.GetProperty("fileId").GetGuid() == file);
        Assert.Equal("Another   dispute", both.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, url, new { hold = false }, Ct)).Status);
        await RefusedAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, $"/api/doc/attachments/{byHand}/legal-hold", new { hold = false }, Ct)).Status);
    }

    [Theory]
    [InlineData("legal.dept: letter of the court")]
    [InlineData("Signed document")]
    [InlineData("audit archive (FR-KRN-AUD-05)")]
    public async Task R3089_FR_KRN_DOC_04_a_reason_a_person_typed_is_never_taken_for_one_of_the_product(string reason)
    {
        await GiveBothAsync("doc.files.legal_hold");
        var file = await RowAsync("doc.files", _company, new() { ["document_type"] = null, ["status"] = "clean", ["legal_hold"] = false, ["legal_hold_reason"] = null, ["retention_until"] = null, ["archived_at"] = null });
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, $"/api/doc/attachments/{file}/legal-hold", new { hold = true, reason }, Ct)).Status);
        var listed = (await _h.GetAsync(_here, "/api/doc/attachments/legal-holds", Ct)).Json.EnumerateArray().Single(x => x.GetProperty("fileId").GetGuid() == file);
        Assert.Equal($"\"{reason}\"", listed.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PutAsync(_here, $"/api/doc/attachments/{file}/legal-hold", new { hold = false }, Ct)).Status);
        Assert.False(await _h.ScalarAsync<bool>("select legal_hold from doc.files where id = $1", Ct, file));
    }

    [Theory]
    [InlineData("hrm.cases")]
    [InlineData("hrm.case_notes")]
    [InlineData("hrm.case_exports")]
    public async Task R3094_FR_KRN_DOC_04_a_file_of_a_confidential_record_is_on_no_list_and_is_held_by_its_module_only(string owner)
    {
        await GiveBothAsync("doc.files.legal_hold", "doc.files.retention_review");
        await _h.GiveAsync(_here, _company, Ct, "org.companies.read");
        var type = "t" + Guid.NewGuid().ToString("N")[..10];
        await RowAsync("doc.retention_rules", _company, new() { ["document_type"] = type, ["keep_months"] = 1, ["legal_minimum_months"] = null, ["action_after"] = "review" });
        Task<Guid> FileAsync(string ownerType, string? reason) => RowAsync("doc.files", _company, new()
        {
            ["owner_id"] = _company, ["is_sensitive"] = false, ["owner_type"] = ownerType, ["file_name"] = type + ".pdf", ["document_type"] = type, ["status"] = "clean", ["legal_hold"] = reason is not null, ["legal_hold_reason"] = reason, ["retention_until"] = new DateOnly(2020, 1, 1),
            ["created_at"] = _h.Clock.UtcNow.AddYears(-5), ["archived_at"] = null,
        });
        var (free, held, other) = (await FileAsync(owner, null), await FileAsync(owner, "The court asked for it"), await FileAsync("org.companies", null));
        var due = (await _h.GetAsync(_here, "/api/doc/attachments/retention-review", Ct)).Body;
        Assert.Contains(other.ToString(), due, StringComparison.Ordinal);
        Assert.DoesNotContain(free.ToString(), due, StringComparison.Ordinal);
        Assert.DoesNotContain(held.ToString(), (await _h.GetAsync(_here, "/api/doc/attachments/legal-holds", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal([other], (await _h.GetAsync(_here, $"/api/doc/attachments/holdable?name={type}", Ct)).Json.GetProperty("files").EnumerateArray().Select(x => x.GetProperty("fileId").GetGuid()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(_here, $"/api/doc/attachments/{free}/legal-hold", new { hold = true, reason = "a dispute" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(_here, $"/api/doc/attachments/{held}/legal-hold", new { hold = false }, Ct)).Status);
    }

    [Fact]
    public async Task R2600_FR_KRN_AUD_04_the_history_of_a_record_asks_the_right_for_the_company_of_the_record()
    {
        var branch = (await _h.PlaceAsync(_company, Ct)).Branch;
        await _h.GiveAsync(_here, _company, Ct, "org.branches.read", "org.branches.update", "aud.history.view");
        await _h.GiveAsync(_there, null, Ct, "org.branches.read");
        await _h.GiveAsync(_there, await _h.CompanyAsync(Ct), Ct, "aud.history.view");
        var read = await _h.GetAsync(_here, $"/api/org/branches/{branch}", Ct);
        var body = System.Text.Json.Nodes.JsonNode.Parse(read.Body)!.AsObject();
        body["code"] = "H" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(_here, $"/api/org/branches/{branch}", body, Ct)).Status);
        var path = $"/api/aud/history/org.branches/{branch}";
        Assert.Contains(body["code"]!.GetValue<string>(), (await _h.GetAsync(_here, path, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(_there, $"/api/org/branches/{branch}", Ct)).Status); // reads the record, not its history
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(_there, path, Ct)).Status);
    }

    [Fact]
    public async Task R2600_FR_KRN_IAM_14_a_waiting_change_of_one_company_is_offered_to_and_rejected_by_its_approver_only()
    {
        await GiveBothAsync("iam.maker_checker.approve", "iam.roles.assign", "iam.users.unlock");
        var maker = await _h.UserAsync(Ct, null, "tenant_admin");
        var role = await _h.RoleAsync(Ct, ["iam.users.unlock"]); // a sensitive permission
        var asked = await _h.PostAsync(maker, "/api/iam/user-roles", new { userId = await _h.UserAsync(Ct), roleId = role, companyId = _company, reason = "test" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("requestId").GetGuid();
        await ShownHereOnlyAsync("/api/iam/maker-checker-requests/pending", id);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(_there, $"/api/iam/maker-checker-requests/{id}/reject", new { reason = "no" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(_here, $"/api/iam/maker-checker-requests/{id}/reject", new { reason = "no" }, Ct)).Status);
    }

    [Fact]
    public async Task R2673_FR_HRM_EMP_02_a_typed_employee_number_needs_the_right_in_the_company_that_gets_it()
    {
        await _h.GiveAsync(_there, null, Ct, "hrm.employments.create", "hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read");
        await _h.GiveAsync(_there, await _h.CompanyAsync(Ct), Ct, "hrm.employments.number_override");
        await _h.GiveAsync(_here, null, Ct, "hrm.employments.create", "hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read");
        await _h.GiveAsync(_here, _company, Ct, "hrm.employments.number_override");
        var (unit, branch) = await _h.PlaceAsync(_company, Ct);
        async Task<Answer> HireAsync(Guid by) => await _h.PostAsync(by, "/api/hrm/employments", new
        {
            personId = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!, companyId = _company, employeeType = "permanent", joiningDate = _h.Today.AddDays(-30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            employeeNo = "T" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant(), assignment = new { orgUnitId = unit, branchId = branch, title = "Officer" },
        }, Ct);
        var refused = await HireAsync(_there);
        Assert.True(refused.Status == HttpStatusCode.Forbidden, refused.Body);
        var hired = await HireAsync(_here);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
    }

    [Fact]
    public async Task R2673_FR_HRM_PRF_01_the_people_and_the_overview_of_a_review_cycle_are_found_only_where_the_right_covers_its_company()
    {
        await GiveBothAsync("hrm.review_participants.read", "hrm.review_cycles.read");
        var cycle = await RowAsync("hrm.review_cycles", _company, new() { ["status"] = "draft" });
        foreach (var path in new[] { $"/api/hrm/performance/cycles/{cycle}/participants", $"/api/hrm/performance/cycles/{cycle}/reviews" })
        {
            var (here, there) = (await _h.GetAsync(_here, path, Ct), await _h.GetAsync(_there, path, Ct));
            Assert.True((here.Status, there.Status) == (HttpStatusCode.OK, HttpStatusCode.NotFound), $"{path}: {here.Status} {here.Body}, {there.Status} {there.Body}");
        }
    }
}
