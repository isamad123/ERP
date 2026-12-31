#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Vault;

/// <summary>
/// The employee document vault (slice S1.24a; FR-HRM-DOC-01 to DOC-03, FR-KRN-DOC-01, GHR-02) through the real API, the real attachment API and owner, the real access engine, the
/// real notification catalogue and a real PostgreSQL. Company dates come from the Asia/Karachi harness clock. Roles are the baseline roles (employee, line manager, HR admin).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class VaultTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Documents = "/api/hrm/documents";
    private const string Attachments = "/api/doc/attachments";
    private const string OwnerType = "hrm.employee_documents";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ helpers

    private static byte[] Pdf(string extra) => Encoding.UTF8.GetBytes("%PDF-1.7\nA paper. " + extra + "\n");

    private async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsync(Guid user, Guid entry, string extra, bool sensitive = true, Guid? replaces = null, byte[]? content = null, string contentType = "application/pdf", string fileName = "paper.pdf")
    {
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // files of one entry are told apart by their time
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent(OwnerType), "OwnerType" }, { new StringContent(entry.ToString()), "OwnerId" }, { new StringContent(sensitive ? "true" : "false"), "IsSensitive" } };
        if (replaces is { } previous)
        {
            form.Add(new StringContent(previous.ToString()), "ReplacesFileId");
        }

        var file = new ByteArrayContent(content ?? Pdf(extra));
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", fileName);
        using var response = await client.PostAsync(new Uri(Attachments, UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private sealed record Rig(ReportOrg Org, Guid Employment, Guid User, Guid Manager, Guid ManagerUser, Guid Stranger, Guid Other);

    /// <summary>An employee with a line manager, a colleague with no part in it, and an HR administrator of another company.</summary>
    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (employment, user) = await o.HireAsync("employee", manager);
        var (_, stranger) = await o.HireAsync("employee", manager);
        var elsewhere = await _h.CompanyAsync(Ct);
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        return new Rig(o, employment, user, manager, managerUser, stranger, other);
    }

    private async Task<Guid> RequestAsync(Rig r, string type, int dueInDays, Guid? employment = null)
    {
        var asked = await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { employment ?? r.Employment }, documentType = type, dueDate = ReportOrg.Iso(r.Org.Today.AddDays(dueInDays)), note = "Please attach a clear copy" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        return asked.Json.GetProperty("created")[0].GetGuid();
    }

    private async Task<JsonElement> EntryAsync(Guid user, Guid id)
    {
        var got = await _h.GetAsync(user, $"{Documents}/{id}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    private async Task<JsonElement> HandInAsync(Guid user, Guid entry, string extra, Guid? replaces = null, object? dates = null)
    {
        var up = await UploadAsync(user, entry, extra, replaces: replaces);
        Assert.True(up.Status == HttpStatusCode.Created, up.Body.ToString());
        var version = (await EntryAsync(user, entry)).GetProperty("rowVersion").GetInt64();
        var submitted = await _h.PostAsync(user, $"{Documents}/{entry}/submit", dates ?? new { rowVersion = version, issueDate = ReportOrg.Iso(_h.Today.AddDays(-400)), expiryDate = ReportOrg.Iso(_h.Today.AddDays(300)) }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.OK, submitted.Body);
        return submitted.Json;
    }

    private async Task DispatchAsync(JobRig rig)
    {
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 50; pass++)
        {
            var outcomes = await dispatcher.DispatchOnceAsync(_h.Code, Ct);
            if (outcomes.Count == 0)
            {
                break;
            }
        }
    }

    private static async Task RunJobAsync(JobRig rig, JobWorker worker, string job)
    {
        await rig.QueueAsync(job, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
    }

    private async Task SetAsync(string key, string layer, Guid? scope, object value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer, scopeId = scope, value, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private Task<long> OutboxAsync(string type, Guid aggregate) =>
        _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, aggregate);

    /// <summary>Items of one kind for a user; <paramref name="about"/> limits them to the entry or employment the link names (the HR role also receives other tests' events).</summary>
    private Task<long> InAppAsync(Guid user, string code, Guid? about = null) =>
        _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2 and ($3::text is null or link like '%' || $3::text || '%')", Ct, user, code, about?.ToString());

    // ------------------------------------------------------------------ requests (FR-HRM-DOC-02) and the vault (FR-HRM-DOC-01)

    [Fact]
    public async Task S124a_FR_HRM_DOC_02_HR_requests_a_paper_the_employee_uploads_HR_rejects_with_a_reason_the_employee_uploads_again_and_HR_verifies()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "national_id", 7);

        // The request shows on the employee's own page, with its due date and note; a colleague sees nothing.
        var mine = await _h.GetAsync(r.User, $"{Documents}?mine=true", Ct);
        Assert.Equal(1, mine.Json.GetProperty("total").GetInt32());
        var shown = mine.Json.GetProperty("items")[0];
        Assert.Equal("requested", shown.GetProperty("status").GetString());
        Assert.Equal(ReportOrg.Iso(r.Org.Today.AddDays(7)), shown.GetProperty("requestedDueDate").GetString());
        Assert.Equal(0, (await _h.GetAsync(r.Stranger, $"{Documents}?mine=true", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Stranger, $"{Documents}/{entry}", Ct)).Status);

        // A second request for the same paper is skipped, not doubled.
        var again = await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "national_id", dueDate = ReportOrg.Iso(r.Org.Today.AddDays(9)) }, Ct);
        Assert.Equal(0, again.Json.GetProperty("created").GetArrayLength());
        Assert.Equal(1, again.Json.GetProperty("skipped").GetArrayLength());

        // The employee hands in; HR rejects with a reason; the employee sees it and hands in a new version; HR verifies.
        var first = await HandInAsync(r.User, entry, "first");
        Assert.Equal("submitted", first.GetProperty("status").GetString());
        var firstFile = first.GetProperty("fileId").GetGuid();
        var rejected = await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/reject", new { reason = "The photo is blurred", rowVersion = first.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        Assert.Equal("rejected", rejected.Json.GetProperty("status").GetString());
        Assert.Equal("The photo is blurred", (await EntryAsync(r.User, entry)).GetProperty("rejectedReason").GetString());

        var second = await HandInAsync(r.User, entry, "second", replaces: firstFile);
        Assert.NotEqual(firstFile, second.GetProperty("fileId").GetGuid());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("rejectedReason").ValueKind);
        var verified = await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = second.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(verified.Status == HttpStatusCode.OK, verified.Body);
        Assert.Equal("verified", verified.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.User, $"{Attachments}/{second.GetProperty("fileId").GetGuid()}/content", Ct)).Status);

        // The employee was told of the request, the rejection and the verification; HR of each hand-in.
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        Assert.Equal(1, await InAppAsync(r.User, "hrm.document.requested"));
        Assert.Equal(1, await InAppAsync(r.User, "hrm.document.rejected"));
        Assert.Equal(1, await InAppAsync(r.User, "hrm.document.verified"));
        Assert.Equal(2, await InAppAsync(r.Org.Approver, "hrm.document.submitted", entry));
        Assert.Contains("The photo is blurred", await _h.ScalarAsync<string>("select body from ntf.in_app_items where user_id = $1 and event_code = 'hrm.document.rejected'", Ct, r.User), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task S124a_FR_HRM_DOC_02_rejecting_needs_a_reason_nobody_decides_their_own_paper_and_a_decision_needs_a_handed_in_paper(bool elsewhere)
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "degree", 5);
        var open = await EntryAsync(r.Org.Hr, entry);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = open.GetProperty("rowVersion").GetInt64() }, Ct)).Status); // nothing handed in yet
        var handed = await HandInAsync(r.User, entry, "degree");
        var version = handed.GetProperty("rowVersion").GetInt64();
        var blank = await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/reject", new { reason = "  ", rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, blank.Status);
        Assert.Equal("errors.hrm.documents.reason_required", blank.Json.GetProperty("errors").GetProperty("reason")[0].GetString());

        // The employee holds only the employee role: no right to verify; an HR person who is also the employee cannot decide their own paper.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, $"{Documents}/{entry}/verify", new { rowVersion = version }, Ct)).Status);
        var another = await _h.LinkAsync(r.Employment, r.Org.Hr, elsewhere, Ct);
        var own = await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = version }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Equal("errors.hrm.documents.own_paper", own.Json.GetProperty("title").GetString());
        await _h.UnlinkAsync(another, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, r.User, r.Employment);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = version - 1 }, Ct)).Status); // stale
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = version }, Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_KRN_DOC_02_an_infected_file_is_not_usable_and_a_wrong_kind_a_large_file_or_one_not_marked_personal_is_refused_when_handed_in()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "passport", 5);
        var version = (await EntryAsync(r.User, entry)).GetProperty("rowVersion").GetInt64();
        var body = new { rowVersion = version, expiryDate = ReportOrg.Iso(_h.Today.AddDays(500)) };

        Assert.Equal("errors.hrm.documents.no_file", (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct)).Json.GetProperty("title").GetString());

        var infected = await UploadAsync(r.User, entry, "x", content: Encoding.ASCII.GetBytes("%PDF-1.7\nX5O!P%@AP EICAR test\n"));
        Assert.Equal("quarantined", infected.Body.GetProperty("status").GetString());
        var refused = await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.documents.file_not_clean", refused.Json.GetProperty("title").GetString());

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(r.User, entry, "plain", content: Encoding.UTF8.GetBytes("just text"), contentType: "text/plain", fileName: "note.txt")).Status);
        Assert.Equal("errors.hrm.documents.file_not_allowed", (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct)).Json.GetProperty("errors").GetProperty("file")[0].GetString());

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(r.User, entry, "open", sensitive: false)).Status);
        Assert.Equal("errors.hrm.documents.file_not_sensitive", (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct)).Json.GetProperty("errors").GetProperty("file")[0].GetString());

        await SetAsync("hrm.documents.max_mb", "tenant", null, 1);
        var big = new byte[(1024 * 1024) + 10];
        Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(big, 0);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(r.User, entry, "big", content: big)).Status);
        Assert.Equal("errors.hrm.documents.file_too_large", (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct)).Json.GetProperty("errors").GetProperty("file")[0].GetString());
        await SetAsync("hrm.documents.max_mb", "tenant", null, 10);

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(r.User, entry, "good")).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", body, Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_a_type_that_expires_needs_an_expiry_date_and_the_dates_are_checked()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "national_id", 5);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(r.User, entry, "id")).Status);
        var version = (await EntryAsync(r.User, entry)).GetProperty("rowVersion").GetInt64();
        var none = await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", new { rowVersion = version }, Ct);
        Assert.Equal("errors.hrm.documents.expiry_required", none.Json.GetProperty("errors").GetProperty("expiryDate")[0].GetString());
        var order = await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", new { rowVersion = version, issueDate = ReportOrg.Iso(_h.Today), expiryDate = ReportOrg.Iso(_h.Today.AddDays(-1)) }, Ct);
        Assert.Equal("errors.hrm.documents.date_order", order.Json.GetProperty("errors").GetProperty("expiryDate")[0].GetString());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", new { rowVersion = version, expiryDate = ReportOrg.Iso(_h.Today.AddDays(40)) }, Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_an_employee_files_a_paper_directly_replaces_it_and_removes_it_but_not_one_HR_asked_for_or_verified()
    {
        var r = await SetUpAsync();
        var created = await _h.PostAsync(r.User, Documents, new { documentType = "degree", title = "BSc" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var entry = created.Json.GetProperty("id").GetGuid();
        Assert.Equal(r.Employment, created.Json.GetProperty("employmentId").GetGuid());
        var done = await HandInAsync(r.User, entry, "bsc", dates: null);
        Assert.Equal("BSc", done.GetProperty("title").GetString());

        // An employee cannot file for a colleague, nor for an unknown type.
        var (colleague, _) = (await _h.ScalarAsync<Guid>("select id from hrm.employments where user_ref = $1", Ct, r.Stranger), 0);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.User, Documents, new { employmentId = colleague, documentType = "degree" }, Ct)).Status);
        Assert.Equal("errors.hrm.documents.type_unknown", (await _h.PostAsync(r.User, Documents, new { documentType = "no_such_type" }, Ct)).Json.GetProperty("errors").GetProperty("documentType")[0].GetString());

        // The employee removes their own unverified paper; the entry disappears from every list.
        Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(r.User, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Org.Hr, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Attachments}?ownerType={OwnerType}&ownerId={entry}", Ct)).Status);

        // A paper HR asked for is not the employee's to remove; HR may.
        var asked = await RequestAsync(r, "degree", 4);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(r.User, $"{Documents}/{asked}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(r.Org.Hr, $"{Documents}/{asked}", Ct)).Status);
    }

    // ------------------------------------------------------------------ access (FR-HRM-DOC-01, GHR-02, ruling Q3)

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_GHR_02_a_restricted_paper_is_invisible_to_the_line_manager_and_a_colleague_visible_to_HR_and_each_HR_view_and_download_is_logged()
    {
        var r = await SetUpAsync();
        // The police certificate is a restricted type that is not "HR only": the employee sees their own, the manager nothing, HR everything.
        var entry = await RequestAsync(r, "police_certificate", 10);
        var handed = await HandInAsync(r.User, entry, "pcc", dates: new { rowVersion = (await EntryAsync(r.User, entry)).GetProperty("rowVersion").GetInt64() });
        var file = handed.GetProperty("fileId").GetGuid();

        foreach (var outsider in new[] { r.ManagerUser, r.Stranger, r.Other })
        {
            Assert.Contains((await _h.GetAsync(outsider, $"{Documents}/{entry}", Ct)).Status, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, $"{Attachments}/{file}/content", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, $"{Attachments}?ownerType={OwnerType}&ownerId={entry}", Ct)).Status);
            var list = await _h.GetAsync(outsider, $"{Documents}?employmentId={r.Employment}", Ct);
            Assert.True(list.Status == HttpStatusCode.Forbidden || list.Json.GetProperty("total").GetInt32() == 0, list.Body);
        }

        // Even a role that may read vault entries in the manager's scope sees nothing of a restricted or personal type when its field rules hide the class.
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.employee_documents.read"], [("*", "all")], [("hrm.employee_documents", "class:restricted", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(viewer, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(viewer, $"{Documents}?employmentId={r.Employment}", Ct)).Json.GetProperty("total").GetInt32());

        // The employee and HR see it; the employee's own view is not logged, HR's view and download are.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.User, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2", Ct, r.User, entry));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Approver, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Approver, $"{Attachments}/{file}/content", Ct)).Status);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and entity_type = 'hrm.employee_documents'", Ct, r.Org.Approver, entry));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and entity_type = 'doc.files'", Ct, r.Org.Approver, file));
        Assert.Equal(1, (await _h.GetAsync(r.Org.Approver, $"{Documents}?employmentId={r.Employment}", Ct)).Json.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_a_type_marked_HR_only_is_hidden_from_the_employee_and_the_employee_sees_only_the_types_they_may_use()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "medical_certificate", 10);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.User, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(r.User, $"{Documents}?mine=true", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(r.User, entry, "mc")).Status);
        Assert.Equal(1, (await _h.GetAsync(r.Org.Hr, $"{Documents}?employmentId={r.Employment}", Ct)).Json.GetProperty("total").GetInt32());

        var forEmployee = (await _h.GetAsync(r.User, "/api/hrm/document-types", Ct)).Json.GetProperty("items");
        Assert.DoesNotContain(forEmployee.EnumerateArray(), t => t.GetProperty("code").GetString() == "medical_certificate");
        var forHr = (await _h.GetAsync(r.Org.Hr, "/api/hrm/document-types", Ct)).Json.GetProperty("items");
        Assert.Contains(forHr.EnumerateArray(), t => t.GetProperty("code").GetString() == "medical_certificate" && t.GetProperty("fieldClass").GetString() == "restricted" && t.GetProperty("hrOnly").GetBoolean());
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_another_company_cannot_see_ask_or_attach_and_a_request_outside_the_scope_creates_nothing()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "degree", 10);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Other, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(r.Other, entry, "x")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(r.Stranger, entry, "y")).Status);
        var asked = await _h.PostAsync(r.Other, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "degree", dueDate = ReportOrg.Iso(_h.Today.AddDays(5)) }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, asked.Status);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.employee_documents where employment_id = $1 and document_type = 'degree'", Ct, r.Employment));
        // A manager has no right to ask; an employee cannot ask for a colleague's papers.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ManagerUser, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "degree", dueDate = ReportOrg.Iso(_h.Today.AddDays(5)) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "degree", dueDate = ReportOrg.Iso(_h.Today.AddDays(5)) }, Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_02_a_request_to_a_selection_makes_one_entry_each_and_checks_the_selection_the_due_date_and_the_type()
    {
        var r = await SetUpAsync();
        var (second, _) = await r.Org.HireAsync();
        var many = await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment, second }, documentType = "degree", dueDate = ReportOrg.Iso(r.Org.Today.AddDays(3)), note = "For the file" }, Ct);
        Assert.Equal(2, many.Json.GetProperty("created").GetArrayLength());
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.employee_documents where document_type = 'degree' and requested_by = $1 and employment_id = any($2)", Ct, r.Org.Hr, new[] { r.Employment, second }));

        string Field(Answer a, string name) => a.Json.GetProperty("errors").GetProperty(name)[0].GetString()!;
        Assert.Equal("errors.hrm.documents.selection_empty", Field(await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = Array.Empty<Guid>(), documentType = "degree", dueDate = ReportOrg.Iso(_h.Today.AddDays(3)) }, Ct), "employmentIds"));
        Assert.Equal("errors.hrm.documents.due_required", Field(await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "passport" }, Ct), "dueDate"));
        Assert.Equal("errors.hrm.documents.type_unknown", Field(await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "nope", dueDate = ReportOrg.Iso(_h.Today.AddDays(3)) }, Ct), "documentType"));
        Assert.Equal("errors.hrm.documents.due_in_past", Field(await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { r.Employment }, documentType = "passport", dueDate = ReportOrg.Iso(r.Org.Today.AddDays(-1)) }, Ct), "dueDate"));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.Org.Hr, "/api/hrm/document-requests", new { employmentIds = new[] { Guid.NewGuid() }, documentType = "passport", dueDate = ReportOrg.Iso(_h.Today.AddDays(3)) }, Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_HR_adds_a_document_type_and_changes_its_details_and_nobody_else_may()
    {
        var r = await SetUpAsync();
        var code = "t" + Guid.NewGuid().ToString("N")[..8];
        var added = await _h.PostAsync(r.Org.Hr, "/api/hrm/document-types", new { code, labelEn = "Visa", labelUr = "ویزا", category = "identity", expires = true, reminderDays = new[] { 14, 3 }, fieldClass = "restricted", hrOnly = false }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        var item = added.Json.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == code);
        Assert.Equal("restricted", item.GetProperty("fieldClass").GetString());
        Assert.Equal(new[] { 14, 3 }, item.GetProperty("reminderDays").EnumerateArray().Select(d => d.GetInt32()).ToArray());
        Assert.False(item.GetProperty("isSystem").GetBoolean());

        var changed = await _h.PutAsync(r.Org.Hr, $"/api/hrm/document-types/{code}", new { fieldClass = "personal", expires = false, rowVersion = item.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        var after = changed.Json.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == code);
        Assert.Equal("personal", after.GetProperty("fieldClass").GetString());
        Assert.Equal("Visa", after.GetProperty("label").GetProperty("en").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(r.Org.Hr, $"/api/hrm/document-types/{code}", new { expires = true, rowVersion = item.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Org.Hr, "/api/hrm/document-types", new { code = "bad" + code, labelEn = "Bad", fieldClass = "secret" }, Ct)).Status);

        // A product type cannot be switched off; a manager or an employee cannot change types.
        var national = (await _h.GetAsync(r.Org.Hr, "/api/hrm/document-types", Ct)).Json.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == "national_id");
        Assert.True(national.GetProperty("isSystem").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(r.Org.Hr, "/api/hrm/document-types/national_id", new { isActive = false, rowVersion = national.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.ManagerUser, "/api/hrm/document-types", new { code = "x" + code, labelEn = "X" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.User, "/api/hrm/document-types", new { code = "y" + code, labelEn = "Y" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(r.User, "/api/hrm/document-types/national_id", new { hrOnly = true, rowVersion = 1 }, Ct)).Status);
    }

    // ------------------------------------------------------------------ reminders (FR-HRM-DOC-02, DOC-03)

    [Fact]
    public async Task S124a_FR_HRM_DOC_03_a_paper_expiring_in_30_days_reminds_the_employee_the_manager_and_HR_once_per_interval_and_a_late_filed_paper_gets_the_nearest_interval_only()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "national_id", 5);
        var done = await HandInAsync(r.User, entry, "id", dates: new { rowVersion = (await EntryAsync(r.User, entry)).GetProperty("rowVersion").GetInt64(), issueDate = ReportOrg.Iso(r.Org.Today.AddDays(-3000)), expiryDate = ReportOrg.Iso(r.Org.Today.AddDays(30)) });
        Assert.Equal(30, done.GetProperty("expiresInDays").GetInt32());

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        // Filed 30 days before expiry: the 30-day reminder only (not also 60); a second run the same day adds nothing.
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring", entry));
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring_hr", entry));
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.expiry_reminders where subject_id = $1", Ct, entry)); // 60 and 30 are recorded
        Assert.Equal(r.User.ToString(), await _h.ScalarAsync<string>("select payload->>'employee_user_id' from hrm.outbox_messages where event_type = 'hrm.document.expiring' and aggregate_id = $1", Ct, entry));
        Assert.Equal(r.ManagerUser.ToString(), await _h.ScalarAsync<string>("select payload->>'manager_user_id' from hrm.outbox_messages where event_type = 'hrm.document.expiring' and aggregate_id = $1", Ct, entry));
        await DispatchAsync(rig);
        Assert.Equal(1, await InAppAsync(r.User, "hrm.document.expiring"));
        Assert.Equal(1, await InAppAsync(r.ManagerUser, "hrm.document.expiring"));
        Assert.Equal(1, await InAppAsync(r.Org.Approver, "hrm.document.expiring_hr", entry));
        Assert.Equal(0, await InAppAsync(r.Stranger, "hrm.document.expiring"));

        // Seven days before expiry the next interval fires; the days in between add nothing.
        _h.Clock.Advance(TimeSpan.FromDays(10));
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring", entry));
        _h.Clock.Advance(TimeSpan.FromDays(14));
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        Assert.Equal(2, await OutboxAsync("hrm.document.expiring", entry));

        // A renewed paper with a new expiry date reminds again; the audience setting leaves HR out.
        await SetAsync("hrm.documents.expiry_audience", "company", r.Org.Company, new[] { "employee" });
        var hrBefore = await OutboxAsync("hrm.document.expiring_hr", entry);
        // A handed-in paper is not handed in again (review M1); a renewal arrives with a new expiry date, here put on the entry directly.
        var version = (await EntryAsync(r.User, entry)).GetProperty("rowVersion").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.User, $"{Documents}/{entry}/submit", new { rowVersion = version, expiryDate = ReportOrg.Iso(r.Org.Today.AddDays(5)) }, Ct)).Status);
        await _h.ExecAsync("update hrm.employee_documents set expiry_date = $1 where id = $2", Ct, r.Org.Today.AddDays(5), entry);
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        Assert.Equal(3, await OutboxAsync("hrm.document.expiring", entry));
        Assert.True(hrBefore >= 1);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_03_an_identifier_with_an_expiry_date_reminds_at_the_company_intervals()
    {
        var r = await SetUpAsync();
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Employment);
        var added = await _h.PostAsync(r.Org.Hr, $"/api/hrm/persons/{person}/identifiers", new { kind = "passport", countryCode = "PK", value = "AB" + Random.Shared.Next(1000000, 9999999), expiryDate = ReportOrg.Iso(r.Org.Today.AddDays(20)) }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        var identifier = added.Json.GetProperty("id").GetGuid();

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        await RunJobAsync(rig, worker, "hrm.document_expiry_reminders");
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring", identifier));
        Assert.Equal("PASSPORT", await _h.ScalarAsync<string>("select payload->>'document_type' from hrm.outbox_messages where event_type = 'hrm.document.expiring' and aggregate_id = $1", Ct, identifier));
        await DispatchAsync(rig);
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'hrm.document.expiring' and body like '%PASSPORT%'", Ct, r.User));
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_02_a_request_past_its_due_date_reminds_the_employee_and_HR_the_next_day_and_then_every_interval()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "degree", 2);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();

        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(0, await OutboxAsync("hrm.document.overdue", entry)); // not yet due
        _h.Clock.Advance(TimeSpan.FromDays(2)); // the due day itself is not overdue
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(0, await OutboxAsync("hrm.document.overdue", entry));
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(1, await OutboxAsync("hrm.document.overdue", entry));
        Assert.Equal(1, await OutboxAsync("hrm.document.overdue_hr", entry));
        _h.Clock.Advance(TimeSpan.FromDays(3));
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(1, await OutboxAsync("hrm.document.overdue", entry));
        _h.Clock.Advance(TimeSpan.FromDays(4)); // 8 days after the due date: the first reminder plus 7
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(2, await OutboxAsync("hrm.document.overdue", entry));
        await DispatchAsync(rig);
        Assert.Equal(2, await InAppAsync(r.User, "hrm.document.overdue"));
        Assert.Equal(2, await InAppAsync(r.Org.Approver, "hrm.document.overdue_hr", entry));

        // The entry is overdue in the list; once handed in it reminds no more.
        var listed = await _h.GetAsync(r.Org.Hr, $"{Documents}?employmentId={r.Employment}&overdue=true", Ct);
        Assert.Equal(1, listed.Json.GetProperty("total").GetInt32());
        await HandInAsync(r.User, entry, "late");
        _h.Clock.Advance(TimeSpan.FromDays(7));
        await RunJobAsync(rig, worker, "hrm.document_requests_due");
        Assert.Equal(2, await OutboxAsync("hrm.document.overdue", entry));
    }

    // ------------------------------------------------------------------ closed generated writes

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_H1_the_generated_endpoints_of_the_vault_table_do_not_exist_so_nothing_bypasses_the_type_rules()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "medical_certificate", 5);
        foreach (var user in new[] { r.Org.Hr, r.User, r.ManagerUser })
        {
            Assert.Contains((await _h.GetAsync(user, "/api/hrm/employee-documents", Ct)).Status, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
            Assert.Contains((await _h.GetAsync(user, $"/api/hrm/employee-documents/{entry}", Ct)).Status, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        }

        Assert.Contains((await _h.PostAsync(r.Org.Hr, "/api/hrm/employee-documents", new { employmentId = r.Employment, documentType = "degree" }, Ct)).Status, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_M1_a_handed_in_or_verified_paper_takes_no_more_files_through_the_file_api()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "degree", 5);
        var done = await HandInAsync(r.User, entry, "first");
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(r.User, entry, "second")).Status); // waiting for a decision
        var file = done.GetProperty("fileId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(r.User, $"{Attachments}/{file}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/verify", new { rowVersion = done.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(r.User, entry, "third", replaces: file)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(r.User, $"{Attachments}/{file}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.User, $"{Attachments}/{file}/content", Ct)).Status);
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_03_M2_a_restricted_paper_is_not_announced_to_the_line_manager_and_an_HR_only_paper_only_to_HR()
    {
        var r = await SetUpAsync();
        var restricted = await RequestAsync(r, "police_certificate", 5);
        var hrOnly = await RequestAsync(r, "medical_certificate", 5);
        foreach (var entry in new[] { restricted, hrOnly })
        {
            var version = (await EntryAsync(r.Org.Hr, entry)).GetProperty("rowVersion").GetInt64();
            var up = await UploadAsync(r.Org.Hr, entry, "hr-" + entry);
            Assert.Equal(HttpStatusCode.Created, up.Status);
            await _h.ExecAsync("update hrm.employee_documents set expiry_date = $1 where id = $2", Ct, r.Org.Today.AddDays(20), entry);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"{Documents}/{entry}/submit", new { rowVersion = version, expiryDate = ReportOrg.Iso(r.Org.Today.AddDays(20)) }, Ct)).Status);
        }

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunJobAsync(rig, rig.Worker(), "hrm.document_expiry_reminders");
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring_hr", restricted));
        Assert.Equal(1, await OutboxAsync("hrm.document.expiring_hr", hrOnly));
        Assert.Equal(r.User.ToString(), await _h.ScalarAsync<string>("select payload->>'employee_user_id' from hrm.outbox_messages where event_type = 'hrm.document.expiring' and aggregate_id = $1", Ct, restricted));
        Assert.Equal("none", await _h.ScalarAsync<string>("select coalesce(payload->>'manager_user_id', 'none') from hrm.outbox_messages where event_type = 'hrm.document.expiring' and aggregate_id = $1", Ct, restricted));
        Assert.Equal(0, await OutboxAsync("hrm.document.expiring", hrOnly)); // nobody but HR is told
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_M3_the_general_option_list_api_cannot_change_the_access_attributes_of_a_document_type()
    {
        var r = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var lists = await _h.GetAsync(admin, "/api/cfg/option-lists", Ct);
        var list = lists.Json.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("code").GetString() == "hrm.document_types").GetProperty("id").GetGuid();
        var detail = await _h.GetAsync(admin, $"/api/cfg/option-lists/{list}", Ct);
        var item = detail.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "police_certificate");
        var edit = await _h.PutAsync(admin, $"/api/cfg/option-lists/{list}/items/{item.GetProperty("id").GetGuid()}", new { label = new { en = "Police character certificate" }, isActive = true, rowVersion = item.GetProperty("rowVersion").GetInt64(), attributes = new { fieldClass = "public", hrOnly = false } }, Ct);
        Assert.True(edit.Status == HttpStatusCode.OK, edit.Body);
        var seen = (await _h.GetAsync(r.Org.Hr, "/api/hrm/document-types", Ct)).Json.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == "police_certificate");
        Assert.Equal("restricted", seen.GetProperty("fieldClass").GetString());
    }

    [Fact]
    public async Task S124a_FR_HRM_DOC_01_M4_an_employee_cannot_remove_a_paper_HR_filed_for_them()
    {
        var r = await SetUpAsync();
        var filed = await _h.PostAsync(r.Org.Hr, Documents, new { employmentId = r.Employment, documentType = "contract_copy" }, Ct);
        Assert.Equal(HttpStatusCode.Created, filed.Status);
        var entry = filed.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(r.User, $"{Documents}/{entry}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Org.Hr, $"{Documents}/{entry}", Ct)).Status);
    }

    // ------------------------------------------------------------------ the rules of keeping reach a paper's file (G9, B45, R-3309)

    private async Task RuleAsync(string type, int months, string action, DateTimeOffset savedAt) => await _h.ExecAsync("""
        insert into doc.retention_rules (id, document_type, keep_months, action_after, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, $5, $6, $5, $6, 1)
        on conflict (document_type) do update set keep_months = excluded.keep_months, action_after = excluded.action_after, updated_at = excluded.updated_at
        """, Ct, Guid.CreateVersion7(), type, months, action, savedAt, Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);

    private async Task<(int Archived, int Deleted)> KeepingAsync()
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        return await Kernel.Infrastructure.Documents.DocumentRetentionJob.ApplyAsync(c, _h.App.Services.GetRequiredService<Kernel.Infrastructure.Documents.IFileStore>(), _h.Clock.UtcNow, null, Ct);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-DOC-01")]
    [Trait("Requirement", "FR-KRN-DOC-04")]
    public async Task G9_FR_HRM_DOC_01_B45_the_file_of_a_paper_carries_its_type_whatever_the_uploader_sends_and_a_rule_of_keeping_ends_it()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "degree", 10);
        await HandInAsync(r.User, entry, "keeping", dates: null);
        var file = await _h.ScalarAsync<Guid>("select file_id from hrm.employee_documents where id = $1", Ct, entry);
        Assert.Equal("degree", await _h.ScalarAsync<string>("select document_type from doc.files where id = $1", Ct, file));

        await RuleAsync("degree", 12, "delete", _h.Clock.UtcNow);
        await KeepingAsync();
        Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file)); // its time is not over
        await _h.ExecAsync("update doc.files set created_at = created_at - interval '13 months' where id = $1", Ct, file);
        await KeepingAsync();
        Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file));
        await _h.ExecAsync("delete from doc.retention_rules where document_type = 'degree'", Ct);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-DOC-01")]
    [Trait("Requirement", "FR-KRN-DOC-04")]
    public async Task G9_FR_HRM_DOC_01_R3309_a_file_from_before_gets_its_type_from_the_daily_job_and_an_older_rule_lists_it_instead_of_destroying_it()
    {
        var r = await SetUpAsync();
        var entry = await RequestAsync(r, "experience_certificate", 10);
        await HandInAsync(r.User, entry, "older");
        var file = await _h.ScalarAsync<Guid>("select file_id from hrm.employee_documents where id = $1", Ct, entry);
        await _h.ExecAsync("update doc.files set document_type = null, created_at = created_at - interval '5 years' where id = $1", Ct, file); // as every such file was stored until now
        await RuleAsync("experience_certificate", 12, "delete", _h.Clock.UtcNow.AddDays(-1));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunJobAsync(rig, rig.Worker(), "hrm.document_expiry_reminders");
        Assert.Equal("experience_certificate", await _h.ScalarAsync<string>("select document_type from doc.files where id = $1", Ct, file));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'doc.files' and entity_id = $1 and changes::text like '%document_type%'", Ct, file));

        // The rule was saved when it did not reach the file: nothing is destroyed; the file waits for a person.
        await KeepingAsync();
        Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file));
        // The paper of an employee is named to whoever may read it (R-3526): the shipped HR administrator, not somebody who only administers.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.DoesNotContain(file.ToString(), (await _h.GetAsync(admin, "/api/doc/attachments/retention-review", Ct)).Body, StringComparison.Ordinal);
        async Task<JsonElement?> DueAsync() => (await _h.GetAsync(hr, "/api/doc/attachments/retention-review", Ct)).Json.EnumerateArray().Cast<JsonElement?>().FirstOrDefault(x => x!.Value.GetProperty("fileId").GetGuid() == file);
        Assert.True((await DueAsync())!.Value.GetProperty("ruleOlder").GetBoolean());

        // Saved again as it stands, on the page of the rules: now it is meant for these files too.
        var rule = (await _h.GetAsync(admin, "/api/doc/retention-rules?limit=200", Ct)).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("documentType").GetString() == "experience_certificate");
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var saved = await _h.PutAsync(admin, $"/api/doc/retention-rules/{rule.GetProperty("id").GetGuid()}", new { documentType = "experience_certificate", keepMonths = 12, actionAfter = "delete", rowVersion = rule.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True((int)saved.Status is >= 200 and < 300, saved.Body);
        Assert.Null(await DueAsync());
        await KeepingAsync();
        Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file));
        await _h.ExecAsync("delete from doc.retention_rules where document_type = 'experience_certificate'", Ct);
    }
}
