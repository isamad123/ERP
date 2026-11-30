using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Publications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Publications;

/// <summary>
/// The policy publication endpoints of slice S1.24c (FR-HRM-DOC-06): HR's list, drafts (multipart: the PDF, the titles in two languages, the audience rule), publishing, new versions, withdrawing, the
/// report; the employee's own page (<c>mine</c>) and "I have read and accept". The generated reads and writes of the tables are closed. Answers are as for the person endpoints.
/// </summary>
public static class PublicationEndpoints
{
    private const string Resource = "hrm.policy_publications";
    private const long MaxUploadBytes = 25L * 1024 * 1024;
    private const long FormOverheadBytes = 1024L * 1024;
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmPublicationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/policy-publications", async ([AsParameters] ListParameters q, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new PublicationQuery(q.CompanyId, q.Status, q.PolicyCode, q.Page ?? 1, q.PageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", PublicationPermissions.Read);
        Tag(app.MapGet("/api/hrm/policy-publications/mine", async (IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(ct).ConfigureAwait(false))), "catalog", PublicationPermissions.Acknowledge);
        Tag(app.MapGet("/api/hrm/policy-publications/{id:guid}", async (Guid id, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Read);
        Tag(app.MapGet("/api/hrm/policy-publications/{id:guid}/report", async (Guid id, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReportAsync(id, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Read);
        Tag(app.MapPost("/api/hrm/policy-publications", async (HttpRequest request, IPublicationService s, CancellationToken ct) =>
        {
            var read = await ReadAsync(request, ct).ConfigureAwait(false);
            return read.Failure ?? PersonEndpoints.Answer(await s.CreateAsync(read.Write!, read.File, ct).ConfigureAwait(false));
        }).DisableAntiforgery().WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxUploadBytes + FormOverheadBytes }),
            "create", PublicationPermissions.Create);
        Tag(app.MapPut("/api/hrm/policy-publications/{id:guid}", async (Guid id, HttpRequest request, IPublicationService s, CancellationToken ct) =>
        {
            var read = await ReadAsync(request, ct).ConfigureAwait(false);
            return read.Failure ?? PersonEndpoints.Answer(await s.UpdateAsync(id, read.Write!, read.File, ct).ConfigureAwait(false));
        }).DisableAntiforgery().WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxUploadBytes + FormOverheadBytes }),
            "record_action", PublicationPermissions.Update);
        Tag(app.MapPost("/api/hrm/policy-publications/{id:guid}/new-version", async (Guid id, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Create);
        Tag(app.MapPost("/api/hrm/policy-publications/{id:guid}/publish", async (Guid id, PublicationAction body, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(id, body.RowVersion, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Publish);
        Tag(app.MapPost("/api/hrm/policy-publications/{id:guid}/withdraw", async (Guid id, PublicationWithdraw body, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, body, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Withdraw);
        Tag(app.MapPost("/api/hrm/policy-publications/{id:guid}/acknowledge", async (Guid id, IPublicationService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, ct).ConfigureAwait(false))), "record_action", PublicationPermissions.Acknowledge);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string permission) =>
        endpoint.WithTags(Resource).WithMetadata(new HrmEndpointMetadata(kind, Resource, permission), Core);

    private sealed record Read(PublicationWrite? Write, PublicationFile? File, IResult? Failure);

    /// <summary>Reads the multipart form: <c>file</c>, <c>companyId</c>, <c>policyCode</c>, <c>titleEn</c>, <c>titleUr</c>, <c>audienceRule</c> (JSON), <c>requiresAck</c>, <c>rowVersion</c>.</summary>
    private static async Task<Read> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasJsonContentType())
        {
            // A change without a new file (and the probes of the isolation suite) may be sent as JSON.
            try
            {
                return new Read(await request.ReadFromJsonAsync<PublicationWrite>(ct).ConfigureAwait(false) ?? new PublicationWrite(null, null, null, null, null, null), null, null);
            }
            catch (JsonException)
            {
                return new Read(null, null, Results.Problem(statusCode: 400, title: PublicationErrors.RuleInvalid));
            }
        }

        if (!request.HasFormContentType)
        {
            return new Read(null, null, Results.Problem(statusCode: 400, title: PublicationErrors.FileRequired));
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return new Read(null, null, Results.Problem(statusCode: 413, title: PublicationErrors.FileNotAllowed));
        }

        PublicationFile? file = null;
        if (form.Files.GetFile("file") is { Length: > 0 } upload)
        {
            if (upload.Length > MaxUploadBytes)
            {
                return new Read(null, null, Results.Problem(statusCode: 413, title: PublicationErrors.FileNotAllowed));
            }

            await using var stream = upload.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            file = new PublicationFile(upload.FileName, buffer.ToArray());
        }

        var title = new Dictionary<string, string>(StringComparer.Ordinal);
        if (form.TryGetValue("titleEn", out var en) && !string.IsNullOrWhiteSpace(en))
        {
            title["en"] = en.ToString();
        }

        if (form.TryGetValue("titleUr", out var ur) && !string.IsNullOrWhiteSpace(ur))
        {
            title["ur"] = ur.ToString();
        }

        JsonElement? rule = null;
        if (form.TryGetValue("audienceRule", out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                rule = JsonDocument.Parse(raw.ToString()).RootElement.Clone();
            }
            catch (JsonException)
            {
                return new Read(null, null, Results.Problem(statusCode: 400, title: PublicationErrors.RuleInvalid));
            }
        }

        var write = new PublicationWrite(
            Guid.TryParse(form["companyId"], out var company) ? company : null,
            form.TryGetValue("policyCode", out var code) ? code.ToString() : null,
            title.Count == 0 ? null : title,
            rule,
            bool.TryParse(form["requiresAck"], out var ack) ? ack : null,
            long.TryParse(form["rowVersion"], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null);
        return new Read(write, file, null);
    }

    /// <summary>The query of the publication list.</summary>
    public sealed class ListParameters
    {
        public Guid? CompanyId { get; init; }

        public string? Status { get; init; }

        public string? PolicyCode { get; init; }

        public int? Page { get; init; }

        public int? PageSize { get; init; }
    }
}
