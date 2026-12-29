using System.Data.Common;
using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.UnitTests.Workflow;

/// <summary>
/// Review S1.10a finding 4 (CR-059): the workflow set-up is checked when a host starts. A document type without exactly
/// one outcome handler, or a wrong manifest, stops the host instead of failing requests at their final decision.
/// </summary>
public sealed class WorkflowStartupCheckTests
{
    private const string Manifest = """
        {"module": "demo", "document_types": [
          {"code": "demo.claim", "entitlement_key": "platform.base", "name": {"en": "Claim", "ur": "دعویٰ"},
           "fields": [{"name": "company", "type": "company", "label": {"en": "Company", "ur": "کمپنی"}}],
           "company_field": "company", "subject_fields": [], "title": {"en": "Claim", "ur": "دعویٰ"}, "link": "/demo/{document_id}",
           "default_route": {"steps": [{"key": "admin", "name": {"en": "Administrator", "ur": "منتظم"}, "approver": {"kind": "role", "role": "tenant_admin"}}]}}
        ]}
        """;

    [Fact]
    public void FR_KRN_WFL_01_CR059_every_document_type_needs_exactly_one_outcome_handler()
    {
        Assert.Empty(WorkflowCatalog.HandlerProblems(["demo.claim", "demo.loan"], ["demo.loan", "demo.claim", "other.type"]));
        Assert.Equal(["demo.claim: no outcome handler is registered"], WorkflowCatalog.HandlerProblems(["demo.claim"], []));
        Assert.Equal(["demo.claim: 2 outcome handlers are registered (one is allowed)"], WorkflowCatalog.HandlerProblems(["demo.claim"], ["demo.claim", "demo.claim"]));
    }

    [Fact]
    public void FR_KRN_WFL_01_CR059_a_host_with_a_document_type_but_no_handler_does_not_start()
    {
        using var missing = Provider(withHandler: false);
        var refused = Assert.Throws<InvalidDataException>(missing.VerifyWorkflow);
        Assert.Contains("demo.claim: no outcome handler is registered", refused.Message, StringComparison.Ordinal);

        using var complete = Provider(withHandler: true);
        complete.VerifyWorkflow();
    }

    [Fact]
    public void FR_KRN_WFL_01_CR059_a_wrong_manifest_stops_the_host_when_it_starts_not_at_the_first_request()
    {
        var services = new ServiceCollection();
        services.AddKernelWorkflow();
        services.AddSingleton<IWorkflowDocumentTypeSource>(new WorkflowManifestSource(Manifest.Replace("\"company_field\": \"company\"", "\"company_field\": \"nothing\"", StringComparison.Ordinal)));
        using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidDataException>(provider.VerifyWorkflow);
    }

    /// <summary>CR-230 (R-3236): a request with a value in the named field has the other title; the field must exist and both titles are checked alike.</summary>
    [Fact]
    public void FR_KRN_WFL_01_CR230_a_title_may_depend_on_a_field_that_has_a_value()
    {
        string With(string field, string title) => Manifest.Replace("\"company_field\"", "\"title_when\": {\"field\": \"" + field + "\", \"title\": " + title + "}, \"company_field\"", StringComparison.Ordinal)
            .Replace("\"fields\": [", "\"fields\": [{\"name\": \"hours\", \"type\": \"number\", \"label\": {\"en\": \"Hours\", \"ur\": \"گھنٹے\"}}, ", StringComparison.Ordinal);
        var type = Assert.Single(WorkflowManifest.Parse(With("hours", "{\"en\": \"{hours} hours\", \"ur\": \"{hours} گھنٹے\"}")));
        Assert.Empty(WorkflowCatalog.Check(type));
        var hours = new Dictionary<string, System.Text.Json.JsonElement> { ["hours"] = System.Text.Json.JsonSerializer.SerializeToElement(2m) };
        Assert.Equal("2 hours", WorkflowCatalog.Render(WorkflowCatalog.TitleOf(type, hours)["en"], Guid.Empty, hours));
        Assert.Equal("Claim", WorkflowCatalog.TitleOf(type, new Dictionary<string, System.Text.Json.JsonElement>())["en"]);

        Assert.Contains(WorkflowCatalog.Check(Assert.Single(WorkflowManifest.Parse(With("nothing", "{\"en\": \"a\", \"ur\": \"b\"}")))), p => p.Contains("title_when 'nothing' names no field", StringComparison.Ordinal));
        Assert.Contains(WorkflowCatalog.Check(Assert.Single(WorkflowManifest.Parse(With("hours", "{\"en\": \"{minutes}\"}")))), p => p.Contains("{minutes} names no field", StringComparison.Ordinal));
        Assert.Contains(WorkflowCatalog.Check(Assert.Single(WorkflowManifest.Parse(With("hours", "{\"en\": \"a\"}")))), p => p.Contains("title_when title needs English and Urdu", StringComparison.Ordinal));

        // The other title names a stored field a customer may class: the type needs a title without it, as for the ordinary title (R-3252).
        var stored = With("hours", "{\"en\": \"{hours} hours\", \"ur\": \"{hours} گھنٹے\"}").Replace("\"name\": \"hours\",", "\"name\": \"hours\", \"of\": \"hrm.leave_requests.hours\",", StringComparison.Ordinal);
        Assert.Contains(WorkflowCatalog.Check(Assert.Single(WorkflowManifest.Parse(stored))), p => p.Contains("closed_title says it without them", StringComparison.Ordinal));
        Assert.Empty(WorkflowCatalog.Check(Assert.Single(WorkflowManifest.Parse(stored.Replace("\"company_field\"", "\"closed_title\": {\"en\": \"Claim\", \"ur\": \"دعویٰ\"}, \"company_field\"", StringComparison.Ordinal)))));
    }

    [Fact]
    public void FR_KRN_WFL_02_R305_the_subject_employment_field_must_be_a_declared_text_field()
    {
        var withFields = Manifest.Replace("\"subject_fields\": []", "\"subject_fields\": [], \"subject_employment_field\": \"employment\"", StringComparison.Ordinal)
            .Replace("{\"name\": \"company\", \"type\": \"company\", \"label\": {\"en\": \"Company\", \"ur\": \"کمپنی\"}}",
                "{\"name\": \"company\", \"type\": \"company\", \"label\": {\"en\": \"Company\", \"ur\": \"کمپنی\"}}, {\"name\": \"employment\", \"type\": \"text\", \"label\": {\"en\": \"E\", \"ur\": \"م\"}}", StringComparison.Ordinal);
        var good = Assert.Single(WorkflowManifest.Parse(withFields));
        Assert.Equal("employment", good.SubjectEmploymentField);
        Assert.Empty(WorkflowCatalog.Check(good));

        Assert.Contains(WorkflowCatalog.Check(good with { SubjectEmploymentField = "company" }), p => p.Contains("subject_employment_field", StringComparison.Ordinal));
    }

    private static ServiceProvider Provider(bool withHandler)
    {
        var services = new ServiceCollection();
        services.AddKernelWorkflow();
        services.AddSingleton<IWorkflowDocumentTypeSource>(new WorkflowManifestSource(Manifest));
        if (withHandler)
        {
            services.AddScoped<IWorkflowOutcomeHandler, ClaimHandler>();
        }

        return services.BuildServiceProvider();
    }

    private sealed class ClaimHandler : IWorkflowOutcomeHandler
    {
        public string DocumentType => "demo.claim";

        public Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
