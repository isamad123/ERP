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
        public Task<byte[]> SignAsync(byte[] pdf, Guid companyId, CancellationToken cancellationToken) =>
            Task.FromResult(pdf.Concat(Encoding.ASCII.GetBytes("\n% signed")).ToArray());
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

        var signed = await PostAsync(admin, $"/api/doc/generated/{id}/sign", new { });
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Text);
        Assert.Equal(id, await _rig.ScalarAsync<Guid>("select signed_from_id from doc.generated_documents where id = $1", Ct, signed.Json.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task FR_KRN_DOC_09_DOC_10_DOC_11_a_job_is_routed_to_a_printer_taken_only_by_its_own_agent_retried_logged_and_reprinted_with_a_reason()
    {
        var admin = await _rig.UserAsync(Ct, "tenant_admin");
        var template = await TemplateAsync(admin, "label-en", "text");
        // New API clients wait for a second administrator by default; this test is about printing, so the company switches that off.
        await _rig.ExecAsync("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, updated_at, updated_by, created_at, created_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2)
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
        Assert.Equal(2, list.Json.GetProperty("items").GetArrayLength());
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'doc.print_jobs' and entity_id = $1", Ct, copy) >= 1);
    }
}
