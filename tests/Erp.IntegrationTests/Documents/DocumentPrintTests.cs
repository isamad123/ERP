#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Documents;

/// <summary>
/// The mark, sending and signing of generated documents (FR-KRN-DOC-07) and the print queue an on-site agent pulls with its own API key
/// (FR-KRN-DOC-09 to -11).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class DocumentPrintTests(TenancyFixture fx) : IAsyncLifetime
{
    private readonly TestTemplateBook _book = new();
    private readonly Signer _signer = new();
    private DocumentRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Signer : IDocumentSigner
    {
        public bool Idle { get; set; }

        public int Calls { get; private set; }

        public Task<SignedDocument> SignAsync(byte[] pdf, Guid companyId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new SignedDocument(Idle ? pdf : [.. pdf, .. Encoding.ASCII.GetBytes("\n% signed")], "test", "CN=Test", DateTimeOffset.UnixEpoch, "ref-1"));
        }
    }

    public async ValueTask InitializeAsync() => _rig = await DocumentRig.StartAsync(fx, Ct, services =>
    {
        services.AddSingleton(_book);
        services.AddScoped<ITemplateDataProvider, TestTemplateProvider>();
        services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>();
        services.AddSingleton<IDocumentSigner>(_signer);
        services.RemoveAll<PdfRendererOptions>();
        services.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
    }, "dp");

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private Task<FileAnswer> PostAsync(Guid user, string path, object body) => _rig.SendAsync(HttpMethod.Post, user, path, Json(body), Ct);

    private Guid Record(Guid reader)
    {
        var record = _rig.Records.Add(_rig.Company, [reader], [reader], [reader]);
        _book.Records[record] = (_rig.Company, new Dictionary<string, object?> { ["employee"] = new Dictionary<string, object?> { ["name"] = "Ayesha Khan" } });
        return record;
    }

    private async Task<Guid> TemplateAsync(Guid admin, string code, string format)
    {
        var created = await PostAsync(admin, "/api/doc/templates", new { code, name = new { en = code }, kind = "form", entityType = TestRecordBook.OwnerType, language = "en", outputFormat = format, body = "^FD{{ employee.name }}^FS" });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        var template = created.Json.GetProperty("id").GetGuid();
        var draft = (await _rig.GetAsync(admin, $"/api/doc/templates/{template}/versions", Ct)).Json[0];
        var activated = await PostAsync(admin, $"/api/doc/templates/versions/{draft.GetProperty("id").GetGuid()}/activate", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() });
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Text);
        return template;
    }

    private async Task<(Guid Id, string Key)> AgentAsync(Guid admin)
    {
        var made = await PostAsync(admin, "/api/iam/api-clients", new { name = "Agent " + Guid.NewGuid().ToString("N")[..8], scopes = new[] { "doc.print_jobs.agent" }, ipAllow = new[] { "10.1.2.0/24" }, rateLimitPerMinute = 600 });
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
        return (made.Json.GetProperty("id").GetGuid(), made.Json.GetProperty("apiKey").GetString()!);
    }

    private async Task<(HttpStatusCode Status, string Text)> AgentCallAsync(string key, HttpMethod method, string path, object? body = null)
    {
        using var client = TenancyFixture.Client(_rig.App, TenancyFixture.HostOf(_rig.Code));
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", "ApiKey " + key);
        request.Headers.Add("X-Test-Remote-Address", "10.1.2.3");
        if (body is not null)
        {
            request.Content = Json(body);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task S194_FR_KRN_IAM_12_FR_KRN_DOC_07_a_document_is_made_sent_signed_and_printed_only_where_the_right_covers_the_records_company()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var there = await _rig.UserAsync(Ct, "tenant_admin"); // reads the record like the first one, and holds every one of these rights for another company
        var template = await TemplateAsync(admin, "s194-en", "pdf");
        var record = _rig.Records.Add(_rig.Company, [admin, there], [admin, there], [admin, there]);
        _book.Records[record] = (_rig.Company, new Dictionary<string, object?> { ["employee"] = new Dictionary<string, object?> { ["name"] = "Ayesha Khan" } });
        var made = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = record });
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(there, "/api/doc/templates/generate", new { templateId = template, ownerId = record })).Status); // while the right is for all companies

        var other = Guid.CreateVersion7();
        await _rig.ExecAsync("insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by) select $1, $2, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, now(), created_by, now(), created_by from org.companies where id = $3", Ct, other, "S194" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), _rig.Company);
        await _rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, there, other);
        foreach (var (path, body) in new (string, object)[]
        {
            ("/api/doc/templates/generate", new { templateId = template, ownerId = record }),
            ($"/api/doc/generated/{id}/send", new { }),
            ($"/api/doc/generated/{id}/sign", new { }),
            ("/api/doc/print-jobs", new { generatedDocumentIds = new[] { id } }),
            ("/api/doc/print-jobs", new { templateId = template, ownerIds = new[] { record } }),
        })
        {
            var refused = await PostAsync(there, path, body);
            Assert.True(refused.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"{path}: {refused.Status} {refused.Text}");
        }
    }

    [Fact]
    public async Task FR_KRN_DOC_07_a_draft_is_marked_it_is_sent_only_to_the_records_own_people_and_a_signed_copy_is_stored()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var template = await TemplateAsync(admin, "mark-en", "pdf");
        var record = Record(admin);

        var made = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = record, draft = true });
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal("draft", await _rig.ScalarAsync<string>("select mark from doc.generated_documents where id = $1", Ct, id));
        Assert.Contains("data-mark", DocumentHtml.Page("x", "en", "DRAFT"), StringComparison.Ordinal);

        var nobody = await PostAsync(admin, $"/api/doc/generated/{id}/send", new { });
        Assert.Contains("errors.doc.no_recipients", nobody.Text, StringComparison.Ordinal);
        var person = await _rig.UserAsync(Ct, "business_user");
        TestTemplateProvider.People[record] = person;
        var sent = await PostAsync(admin, $"/api/doc/generated/{id}/send", new { });
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Text);
        var payload = await _rig.ScalarAsync<string>("select payload::text from doc.outbox_messages where aggregate_id = $1 and event_type = 'kernel.doc.document_sent'", Ct, id);
        Assert.Contains(person.ToString(), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("Ayesha", payload, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(person, $"/api/doc/generated/{id}/send", new { })).Status);

        // A draft is never signed (review S1.74 part c2 M3), nor is a document when the adapter changes nothing.
        Assert.Contains("errors.doc.not_signable", (await PostAsync(admin, $"/api/doc/generated/{id}/sign", new { })).Text, StringComparison.Ordinal);
        var final = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = record });
        var finalId = final.Json.GetProperty("id").GetGuid();
        _signer.Idle = true;
        Assert.Contains("errors.doc.not_signable", (await PostAsync(admin, $"/api/doc/generated/{finalId}/sign", new { })).Text, StringComparison.Ordinal);
        _signer.Idle = false;

        // A record that takes no new file is refused before the adapter signs anything (re-check R4).
        var readOnly = _rig.Records.Add(_rig.Company, [admin], [], [admin]);
        _book.Records[readOnly] = (_rig.Company, new Dictionary<string, object?> { ["employee"] = new Dictionary<string, object?> { ["name"] = "Ayesha Khan" } });
        var owner = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = record });
        var moved = owner.Json.GetProperty("id").GetGuid();
        await _rig.ExecAsync("alter table doc.generated_documents disable trigger user", Ct);
        await _rig.ExecAsync("update doc.generated_documents set owner_id = $2 where id = $1", Ct, moved, readOnly);
        await _rig.ExecAsync("alter table doc.generated_documents enable trigger user", Ct);
        await _rig.ExecAsync("update doc.files set owner_id = $2 where id = (select file_id from doc.generated_documents where id = $1)", Ct, moved, readOnly);
        var calls = _signer.Calls;
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(admin, $"/api/doc/generated/{moved}/sign", new { })).Status);
        Assert.Equal(calls, _signer.Calls);

        var signed = await PostAsync(admin, $"/api/doc/generated/{finalId}/sign", new { });
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Text);
        var copy = signed.Json.GetProperty("id").GetGuid();
        Assert.Equal(finalId, await _rig.ScalarAsync<Guid>("select signed_from_id from doc.generated_documents where id = $1", Ct, copy));
        Assert.Equal("CN=Test", await _rig.ScalarAsync<string>("select signature ->> 'signer' from doc.generated_documents where id = $1", Ct, copy));
        Assert.Contains("errors.doc.not_signable", (await PostAsync(admin, $"/api/doc/generated/{finalId}/sign", new { })).Text, StringComparison.Ordinal);
        Assert.Contains("errors.doc.not_signable", (await PostAsync(admin, $"/api/doc/generated/{copy}/sign", new { })).Text, StringComparison.Ordinal);

        // The signed file is held and keeps its kind, so it is neither removed nor replaced (M2).
        var file = signed.Json.GetProperty("fileId").GetGuid();
        Assert.True(await _rig.ScalarAsync<bool>("select legal_hold and document_type = 'mark-en' from doc.files where id = $1", Ct, file));
        var removed = await _rig.SendAsync(HttpMethod.Delete, admin, $"/api/doc/attachments/{file}", null, Ct);
        Assert.True(removed.Status != HttpStatusCode.NoContent, removed.Text);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(TestRecordBook.OwnerType), "ownerType" },
            { new StringContent(record.ToString()), "ownerId" },
            { new StringContent(file.ToString()), "replacesFileId" },
            { new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 other")), "file", "other.pdf" },
        };
        var replaced = await _rig.SendAsync(HttpMethod.Post, admin, "/api/doc/attachments", form, Ct);
        Assert.Equal(HttpStatusCode.Conflict, replaced.Status);
    }

    [Fact]
    public async Task FR_KRN_DOC_09_DOC_10_DOC_11_a_job_is_routed_to_a_printer_taken_only_by_its_own_agent_retried_logged_and_reprinted_with_a_reason()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var template = await TemplateAsync(admin, "label-en", "text");
        // New API clients wait for a second administrator by default; this test is about printing, so the company switches that off.
        await _rig.ExecAsync("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, updated_at, updated_by, created_at, created_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2) on conflict (setting_key, layer, scope_id) do nothing
            """, Ct, Guid.CreateVersion7(), Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var (agent, key) = await AgentAsync(admin);
        var (_, otherKey) = await AgentAsync(admin);
        var record = Record(admin);

        var none = await PostAsync(admin, "/api/doc/print-jobs", new { templateId = template, ownerIds = new[] { record } });
        Assert.Contains("errors.doc.no_printer", none.Text, StringComparison.Ordinal);
        var printer = await PostAsync(admin, "/api/doc/printers", new { code = "zebra1", name = "Store labels", kind = "label", routes = new[] { "label-en" }, apiClientId = agent });
        Assert.True(printer.Status == HttpStatusCode.Created, printer.Text);

        var queued = await PostAsync(admin, "/api/doc/print-jobs", new { templateId = template, ownerIds = new[] { record }, copies = 2 });
        Assert.True(queued.Status == HttpStatusCode.OK, queued.Text);
        var job = queued.Json.GetProperty("items")[0];
        var id = job.GetProperty("id").GetGuid();
        Assert.Equal("queued", job.GetProperty("status").GetString());

        // Another agent sees nothing of it, and a person is not an agent.
        Assert.Equal(HttpStatusCode.NoContent, (await AgentCallAsync(otherKey, HttpMethod.Post, "/api/doc/print-agent/jobs/claim")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(admin, "/api/doc/print-agent/jobs/claim", new { })).Status);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claimed = await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim");
            Assert.True(claimed.Status == HttpStatusCode.OK, claimed.Text);
            var content = await AgentCallAsync(key, HttpMethod.Get, $"/api/doc/print-agent/jobs/{id}/content");
            Assert.Equal("^FDAyesha Khan^FS", content.Text);
            Assert.Equal(HttpStatusCode.NotFound, (await AgentCallAsync(otherKey, HttpMethod.Get, $"/api/doc/print-agent/jobs/{id}/content")).Status);
            var reported = await AgentCallAsync(key, HttpMethod.Post, $"/api/doc/print-agent/jobs/{id}/result", new { ok = false, errorCode = "paper_out" });
            Assert.True(reported.Status == HttpStatusCode.NoContent, reported.Text);
        }

        Assert.Equal("failed", await _rig.ScalarAsync<string>("select status from doc.print_jobs where id = $1", Ct, id));
        Assert.Equal("paper_out", await _rig.ScalarAsync<string>("select error_code from doc.print_jobs where id = $1", Ct, id));
        Assert.Equal(HttpStatusCode.NoContent, (await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim")).Status);

        var silent = await PostAsync(admin, $"/api/doc/print-jobs/{id}/reprint", new { reason = " " });
        Assert.Equal(HttpStatusCode.BadRequest, silent.Status);
        var again = await PostAsync(admin, $"/api/doc/print-jobs/{id}/reprint", new { reason = "the printer had no paper" });
        Assert.True(again.Status == HttpStatusCode.OK, again.Text);
        var copy = again.Json.GetProperty("id").GetGuid();
        Assert.Equal(id, again.Json.GetProperty("reprintOfId").GetGuid());
        await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim");
        Assert.Equal(HttpStatusCode.NoContent, (await AgentCallAsync(key, HttpMethod.Post, $"/api/doc/print-agent/jobs/{copy}/result", new { ok = true })).Status);
        // The spool copy is destroyed once the job has ended.
        Assert.Equal(0L, await _rig.ScalarAsync<long>("select count(*) from doc.print_jobs where id = $1 and spool_file_id is not null", Ct, copy));
        var list = await _rig.GetAsync(admin, "/api/doc/print-jobs", Ct);
        // The customer is shared with the other tests of this class: this job and its reprint are each listed once.
        var listed = list.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        Assert.Single(listed, x => x == id);
        Assert.Single(listed, x => x == copy);
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'doc.print_jobs' and entity_id = $1", Ct, copy) >= 1);
    }

    private async Task<(Guid Template, Guid Agent, string Key)> LabelSetupAsync(Guid admin, string code, string kind = "label")
    {
        var template = await TemplateAsync(admin, code, "text");
        await _rig.ExecAsync("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, updated_at, updated_by, created_at, created_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2) on conflict (setting_key, layer, scope_id) do nothing
            """, Ct, Guid.CreateVersion7(), Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var (agent, key) = await AgentAsync(admin);
        var printer = await PostAsync(admin, "/api/doc/printers", new { code = "p_" + code.Replace('-', '_'), name = code, kind, routes = new[] { code }, apiClientId = agent });
        Assert.True(printer.Status == HttpStatusCode.Created, printer.Text);
        return (template, agent, key);
    }

    private async Task<Guid> QueuedAsync(Guid admin, Guid template, Guid record)
    {
        var queued = await PostAsync(admin, "/api/doc/print-jobs", new { templateId = template, ownerIds = new[] { record } });
        Assert.True(queued.Status == HttpStatusCode.OK, queued.Text);
        return queued.Json.GetProperty("items")[0].GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FR_KRN_DOC_09_S174c_review_H1_a_job_nobody_finishes_ends_and_loses_its_copy_and_can_be_cancelled()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var (template, _, key) = await LabelSetupAsync(admin, "label-h1");
        var id = await QueuedAsync(admin, template, Record(admin));
        var file = await _rig.ScalarAsync<Guid>("select spool_file_id from doc.print_jobs where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.OK, (await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim")).Status);

        // The agent's time is over: the content is no longer given.
        await _rig.ExecAsync("update doc.print_jobs set taken_at = taken_at - interval '11 minutes' where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.Gone, (await AgentCallAsync(key, HttpMethod.Get, $"/api/doc/print-agent/jobs/{id}/content")).Status);

        await _rig.ExecAsync("update doc.print_jobs set created_at = created_at - interval '8 days' where id = $1", Ct, id);
        await using var jobs = await Jobs.JobRig.ForExistingAsync(fx, _rig.Code, _rig.Clock, Ct);
        await jobs.QueueAsync("kernel.print_job_expiry", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => DocumentTestServices.Register(s, _rig.Root)), Ct);
        Assert.Equal("failed", await _rig.ScalarAsync<string>("select status from doc.print_jobs where id = $1", Ct, id));
        Assert.Equal("expired", await _rig.ScalarAsync<string>("select error_code from doc.print_jobs where id = $1", Ct, id));
        Assert.True(await _rig.ScalarAsync<bool>("select spool_file_id is null from doc.print_jobs where id = $1", Ct, id));
        Assert.NotEqual("clean", await _rig.ScalarAsync<string>("select status from doc.files where id = $1", Ct, file));

        var other = await QueuedAsync(admin, template, Record(admin));
        var cancelled = await PostAsync(admin, $"/api/doc/print-jobs/{other}/cancel", new { });
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Text);
        Assert.Equal("cancelled", cancelled.Json.GetProperty("errorCode").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(admin, $"/api/doc/print-jobs/{other}/cancel", new { })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim")).Status);
    }

    [Fact]
    public async Task FR_KRN_DOC_09_S174c_recheck_R1_a_print_copy_no_job_points_to_is_destroyed()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var (template, _, _) = await LabelSetupAsync(admin, "orphan-en", "document");
        var documents = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var made = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = Record(admin), storeText = true });
            Assert.True(made.Status == HttpStatusCode.Created, made.Text);
            documents.Add(made.Json.GetProperty("id").GetGuid());
        }

        // A batch whose second file is not ready leaves neither a job nor a copy.
        await _rig.ExecAsync("update doc.files set status = 'uploading' where id = (select file_id from doc.generated_documents where id = $1)", Ct, documents[1]);
        const string Stored = "select count(*) from doc.files where owner_type = 'doc.print_jobs' and storage_key <> 'purged'";
        var before = await _rig.ScalarAsync<long>(Stored, Ct);
        var failing = await PostAsync(admin, "/api/doc/print-jobs", new { generatedDocumentIds = documents });
        Assert.True(failing.Status == HttpStatusCode.Conflict, failing.Text);
        Assert.Equal(before, await _rig.ScalarAsync<long>(Stored, Ct));

        // A copy left by a crash (its job lost its link) is destroyed by the clean-up job once it is an hour old.
        var queued = await PostAsync(admin, "/api/doc/print-jobs", new { generatedDocumentIds = new[] { documents[0] } });
        Assert.True(queued.Status == HttpStatusCode.OK, queued.Text);
        var job = queued.Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var file = await _rig.ScalarAsync<Guid>("select spool_file_id from doc.print_jobs where id = $1", Ct, job);
        await _rig.ExecAsync("update doc.print_jobs set spool_file_id = null, status = 'failed', error_code = 'probe', finished_at = now() where id = $1", Ct, job);
        await _rig.ExecAsync("update doc.files set created_at = created_at - interval '2 hours' where id = $1", Ct, file);
        await using var jobs = await Jobs.JobRig.ForExistingAsync(fx, _rig.Code, _rig.Clock, Ct);
        await jobs.QueueAsync("kernel.print_job_expiry", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => DocumentTestServices.Register(s, _rig.Root)), Ct);
        Assert.Equal("purged", await _rig.ScalarAsync<string>("select storage_key from doc.files where id = $1", Ct, file));

        // A reprint whose job cannot be written destroys its copy at once (re-check of review S1.74 part c2).
        var stored = await _rig.ScalarAsync<long>(Stored, Ct);
        await _rig.ExecAsync("create function doc.probe_refuse() returns trigger language plpgsql as $$ begin raise exception 'probe'; end $$", Ct);
        await _rig.ExecAsync("create trigger probe_refuse before insert on doc.print_jobs for each row execute function doc.probe_refuse()", Ct);
        try
        {
            // The test host passes the unhandled database error on to the caller.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => PostAsync(admin, $"/api/doc/print-jobs/{job}/reprint", new { reason = "the printer had no paper" }));
            Assert.Contains("probe", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            await _rig.ExecAsync("drop trigger probe_refuse on doc.print_jobs", Ct);
            await _rig.ExecAsync("drop function doc.probe_refuse()", Ct);
        }

        Assert.Equal(stored, await _rig.ScalarAsync<long>(Stored, Ct));
    }

    [Fact]
    public async Task FR_KRN_DOC_09_S174c_recheck_L1_to_L5_a_cheque_goes_once_a_read_is_logged_a_destroyed_copy_is_gone_and_wrong_clients_and_text_drafts_are_refused()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var (template, _, key) = await LabelSetupAsync(admin, "cheque-en", "cheque");

        // Only a client that holds the agent scope can own a printer.
        var other = await PostAsync(admin, "/api/iam/api-clients", new { name = "No agent " + Guid.NewGuid().ToString("N")[..8], scopes = new[] { "hrm.attendance_devices.push" }, ipAllow = new[] { "10.1.2.0/24" }, rateLimitPerMinute = 60 });
        Assert.True(other.Status == HttpStatusCode.Created, other.Text);
        var wrong = await PostAsync(admin, "/api/doc/printers", new { code = "wrong_agent", name = "Wrong", kind = "cheque", routes = Array.Empty<string>(), apiClientId = other.Json.GetProperty("id").GetGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);

        // A draft made as text records no mark: a mark is only ever on a page.
        var draft = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = Record(admin), draft = true, storeText = true });
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Text);
        Assert.True(await _rig.ScalarAsync<bool>("select mark is null from doc.generated_documents where id = $1", Ct, draft.Json.GetProperty("id").GetGuid()));

        var id = await QueuedAsync(admin, template, Record(admin));
        await _rig.ExecAsync("update doc.files set is_sensitive = true where id = (select g.file_id from doc.print_jobs j join doc.generated_documents g on g.id = j.generated_document_id where j.id = $1)", Ct, id);
        var claimed = await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim");
        Assert.Equal(HttpStatusCode.OK, claimed.Status);
        Assert.Equal(HttpStatusCode.OK, (await AgentCallAsync(key, HttpMethod.Get, $"/api/doc/print-agent/jobs/{id}/content")).Status);
        Assert.Equal(1L, await _rig.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'doc.print_jobs' and entity_id = $1", Ct, id));

        var file = await _rig.ScalarAsync<Guid>("select spool_file_id from doc.print_jobs where id = $1", Ct, id);
        await _rig.ExecAsync("update doc.files set status = 'deleted', storage_key = 'purged' where id = $1", Ct, file);
        Assert.Equal(HttpStatusCode.Gone, (await AgentCallAsync(key, HttpMethod.Get, $"/api/doc/print-agent/jobs/{id}/content")).Status);

        // A cheque job whose agent went quiet is not offered again.
        await _rig.ExecAsync("update doc.print_jobs set taken_at = taken_at - interval '11 minutes' where id = $1", Ct, id);
        Assert.Equal(HttpStatusCode.NoContent, (await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim")).Status);
    }

    [Fact]
    public async Task FR_KRN_DOC_11_S174c_review_M1_M4_M5_a_stored_document_prints_a_failing_batch_leaves_nothing_and_a_name_adds_no_label_command()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var (template, _, key) = await LabelSetupAsync(admin, "label-m5");
        var record = Record(admin);
        _book.Records[record] = (_rig.Company, new Dictionary<string, object?> { ["employee"] = new Dictionary<string, object?> { ["name"] = "Ali^FS^XZ~JR^XA^FDforged\nx" } });

        const string Made = "select (select count(*) from doc.print_jobs) * 1000 + (select count(*) from doc.generated_documents)";
        var before = await _rig.ScalarAsync<long>(Made, Ct);
        var failing = await PostAsync(admin, "/api/doc/print-jobs", new { templateId = template, ownerIds = new[] { record, Record(admin), Guid.CreateVersion7() } });
        Assert.Equal(HttpStatusCode.NotFound, failing.Status);
        Assert.Equal(before, await _rig.ScalarAsync<long>(Made, Ct));

        await QueuedAsync(admin, template, record);
        var claimed = await AgentCallAsync(key, HttpMethod.Post, "/api/doc/print-agent/jobs/claim");
        using var job = JsonDocument.Parse(claimed.Text);
        var content = await AgentCallAsync(key, HttpMethod.Get, $"/api/doc/print-agent/jobs/{job.RootElement.GetProperty("id").GetGuid()}/content");
        Assert.Equal("^FDAliFSXZJRXAFDforgedx^FS", content.Text);

        // A record type that was not declared printable is closed, also for a document already made.
        var closed = await _rig.ScalarAsync<long>("select count(*) from doc.print_jobs", Ct);
        var other = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = template, ownerId = Record(admin), storeText = true });
        await _rig.ExecAsync("alter table doc.generated_documents disable trigger user", Ct);
        await _rig.ExecAsync("update doc.generated_documents set owner_type = 'probe.closed' where id = $1", Ct, other.Json.GetProperty("id").GetGuid());
        await _rig.ExecAsync("alter table doc.generated_documents enable trigger user", Ct);
        var refused = await PostAsync(admin, "/api/doc/print-jobs", new { generatedDocumentIds = new[] { other.Json.GetProperty("id").GetGuid() } });
        Assert.Contains("errors.doc.not_printable", refused.Text, StringComparison.Ordinal);
        Assert.Equal(closed, await _rig.ScalarAsync<long>("select count(*) from doc.print_jobs", Ct));

        // A document already made is printed as it is (M1).
        var (document, _, _) = await LabelSetupAsync(admin, "stored-en", "document");
        var made = await PostAsync(admin, "/api/doc/templates/generate", new { templateId = document, ownerId = Record(admin), storeText = true });
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
        var printed = await PostAsync(admin, "/api/doc/print-jobs", new { generatedDocumentIds = new[] { made.Json.GetProperty("id").GetGuid() }, printerId = await _rig.ScalarAsync<Guid>("select id from doc.printers where code = 'p_stored_en'", Ct) });
        Assert.True(printed.Status == HttpStatusCode.OK, printed.Text);
        Assert.Equal(made.Json.GetProperty("id").GetGuid(), printed.Json.GetProperty("items")[0].GetProperty("generatedDocumentId").GetGuid());
    }
}
