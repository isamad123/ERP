using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Letters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Api.Letters;

/// <summary>
/// The letter endpoints of slice S1.24b (FR-HRM-DOC-04, -05, -07, -08): the letters the caller may see (<c>/api/hrm/letters</c>, <c>mine</c> and <c>toAcknowledge</c> for the employee's page),
/// drafting, the maker's own words of a draft, a PDF preview, sending for approval, issuing, cancelling (with reissue), the employee's acknowledgement, the letter a self-service request makes, the letter an
/// employment event proposes, and the letter types (<c>/api/hrm/letter-types</c>). The generated reads and writes of the table are closed. Answers are as for the person endpoints.
/// </summary>
public static class LetterEndpoints
{
    private const string Resource = "hrm.employee_letters";
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmLetterEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/letters", async ([AsParameters] ListParameters q, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new LetterQuery(q.EmploymentId, q.Status, q.LetterType, q.Mine ?? false, q.ToAcknowledge ?? false, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", LetterPermissions.Read);
        Tag(app.MapGet("/api/hrm/letters/{id:guid}", async (Guid id, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView, ShowsSalary), "record_action", LetterPermissions.Read);
        Tag(app.MapGet("/api/hrm/letters/{id:guid}/preview", async (Guid id, ILetterService s, CancellationToken ct) =>
        {
            var result = await s.PreviewAsync(id, ct).ConfigureAwait(false);
            return result.Outcome == PeopleOutcome.Done && result.Body is byte[] pdf ? Results.File(pdf, "application/pdf") : PersonEndpoints.Answer(result);
        }).RequireDeviceGate(DeviceGate.PayslipView, ShowsSalary), "record_action", LetterPermissions.Read);
        Tag(app.MapPost("/api/hrm/letters", async (LetterDraftInput body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftAsync(body, ct).ConfigureAwait(false))), "create", LetterPermissions.Create);
        Tag(app.MapPost("/api/hrm/letters/from-event/{eventId:guid}", async (Guid eventId, EventBody body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProposeForEventAsync(eventId, body.Language, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Create);
        Tag(app.MapPost("/api/hrm/letters/requests", async (RequestBody body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestAsync(body.LetterType, body.Language, ct).ConfigureAwait(false))), "create", LetterPermissions.Request);
        Tag(app.MapPut("/api/hrm/letters/{id:guid}/text", async (Guid id, LetterTextEdit body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeTextAsync(id, body, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Update);
        Tag(app.MapPost("/api/hrm/letters/{id:guid}/submit", async (Guid id, LetterAction body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body.RowVersion, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Update);
        Tag(app.MapPost("/api/hrm/letters/{id:guid}/issue", async (Guid id, LetterAction body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IssueAsync(id, body.RowVersion, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Issue);
        Tag(app.MapPost("/api/hrm/letters/{id:guid}/cancel", async (Guid id, LetterCancel body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Cancel);
        Tag(app.MapPost("/api/hrm/letters/{id:guid}/acknowledge", async (Guid id, LetterAction body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, body.RowVersion, ct).ConfigureAwait(false))), "record_action", LetterPermissions.Acknowledge);
        Tag(app.MapGet("/api/hrm/letter-types", async (ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TypesAsync(ct).ConfigureAwait(false))), "catalog", LetterPermissions.Read);
        Wide(app.MapPost("/api/hrm/letter-types", async (LetterTypeWrite body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveTypeAsync(null, body, ct).ConfigureAwait(false))), "create", LetterPermissions.ManageTypes);
        Wide(app.MapPut("/api/hrm/letter-types/{code}", async (string code, LetterTypeWrite body, ILetterService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveTypeAsync(code, body, ct).ConfigureAwait(false))), "record_action", LetterPermissions.ManageTypes);
        return app;
    }

    /// <summary>S1.76b (FR-HRM-MSEC-09, R-2318): a letter that states the salary is a view of the person's pay; every other letter opens without the phone gate.</summary>
    private static async Task<bool> ShowsSalary(HttpContext http) =>
        Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id)
        && await http.RequestServices.GetRequiredService<ILetterService>().ShowsSalaryAsync(id, http.RequestAborted).ConfigureAwait(false);

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) =>
        endpoint.WithTags(Resource).WithMetadata(new HrmEndpointMetadata(kind, Resource, permission), Core);

    /// <summary>The language of a letter proposed for an employment event.</summary>
    public sealed record EventBody(string? Language);

    /// <summary>A self-service request for one's own letter.</summary>
    public sealed record RequestBody(string LetterType, string? Language);

    /// <summary>The query of the letter list.</summary>
    public sealed class ListParameters
    {
        public Guid? EmploymentId { get; init; }

        public string? Status { get; init; }

        public string? LetterType { get; init; }

        public bool? Mine { get; init; }

        public bool? ToAcknowledge { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }
}
