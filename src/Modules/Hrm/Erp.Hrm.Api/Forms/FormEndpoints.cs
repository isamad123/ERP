using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Forms;

/// <summary>
/// The form designer and response endpoints of slice S1.48 (FR-HRM-PRF-03, FR-HRM-ONB-12). Designing (forms, draft versions, publishing, retiring) needs <c>hrm.form_definitions.design</c>; answering
/// needs <c>hrm.form_responses.respond</c> and the data scope of the grant. Reads of the form rows stay the generated <c>/api/hrm/form-definitions</c>, <c>/form-versions</c> and <c>/form-responses</c>
/// (HR only: they show every section); a person who answers reads through the endpoints here, which hide the sections their role may not see. Answers are as for the person endpoints.
/// </summary>
public static class FormEndpoints
{
    private const string Definitions = "hrm.form_definitions";
    private const string Versions = "hrm.form_versions";
    private const string Responses = "hrm.form_responses";
    private static readonly EntitlementMetadata Performance = new("hrm.performance", "hrm");

    public static IEndpointRouteBuilder MapHrmFormEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapPost("/api/hrm/forms", async (FormRequest body, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Definitions, FormPermissions.Design);
        Tag(app.MapPut("/api/hrm/forms/{id:guid}", async (Guid id, FormRequest body, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Definitions, FormPermissions.Design);
        Tag(app.MapGet("/api/hrm/forms/{id:guid}/detail", async (Guid id, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DetailAsync(id, ct).ConfigureAwait(false))), "record_action", Definitions, FormPermissions.Design);
        Tag(app.MapPost("/api/hrm/forms/{id:guid}/versions", async (Guid id, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, ct).ConfigureAwait(false))), "record_action", Definitions, FormPermissions.Design);
        Tag(app.MapPost("/api/hrm/forms/{id:guid}/retire", async (Guid id, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAsync(id, ct).ConfigureAwait(false))), "record_action", Definitions, FormPermissions.Design);
        Tag(app.MapPut("/api/hrm/form-versions/{id:guid}/schema", async (Guid id, FormSchemaRequest body, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveSchemaAsync(id, body, ct).ConfigureAwait(false))), "record_action", Versions, FormPermissions.Design);
        Tag(app.MapPost("/api/hrm/form-versions/{id:guid}/publish", async (Guid id, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(id, ct).ConfigureAwait(false))), "record_action", Versions, FormPermissions.Design);
        // The preview is open to anyone who answers (their own role's view); a designer may ask for another role with ?roles=manager,hr.
        Tag(app.MapGet("/api/hrm/form-versions/{id:guid}/preview", async (Guid id, [FromQuery] string? roles, IFormService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(id, roles?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), ct).ConfigureAwait(false))), "record_action", Versions, FormPermissions.Respond);

        Tag(app.MapPost("/api/hrm/form-responses", async (FormResponseStartRequest body, IFormResponses s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StartAsync(body, ct).ConfigureAwait(false))), "create", Responses, FormPermissions.Respond);
        Tag(app.MapGet("/api/hrm/form-responses/mine", async ([FromQuery] Guid? subjectEmploymentId, [FromQuery] string? contextType, [FromQuery] Guid? contextId, IFormResponses s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(subjectEmploymentId, contextType, contextId, ct).ConfigureAwait(false))), "catalog", Responses, FormPermissions.Respond);
        Tag(app.MapGet("/api/hrm/form-responses/{id:guid}/detail", async (Guid id, IFormResponses s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DetailAsync(id, ct).ConfigureAwait(false))), "record_action", Responses, FormPermissions.Respond);
        Tag(app.MapPut("/api/hrm/form-responses/{id:guid}/answers", async (Guid id, FormAnswersRequest body, IFormResponses s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(id, body, ct).ConfigureAwait(false))), "record_action", Responses, FormPermissions.Respond);
        Tag(app.MapPost("/api/hrm/form-responses/{id:guid}/submit", async (Guid id, IFormResponses s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, startSignOff: true, ct).ConfigureAwait(false))), "record_action", Responses, FormPermissions.Respond);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Performance);
}
