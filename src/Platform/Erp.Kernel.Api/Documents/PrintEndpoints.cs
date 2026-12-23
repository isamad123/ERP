using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Application.Documents;
using Erp.Kernel.Contracts.Documents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Documents;

/// <summary>
/// Sending and signing generated documents, printers, print jobs and the print agent's calls (FR-KRN-DOC-07, -09 to -11; slice S1.74c, R-1712,
/// R-1713, R-1719). The customer comes from the host. The agent's three calls are open only to an API client holding the agent scope, and it sees only
/// the jobs of the printers bound to it. Error titles are localization keys (<c>documents.*.json</c>).
/// </summary>
public static class PrintEndpoints
{
    public static IEndpointRouteBuilder MapPrintEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var documents = app.MapGroup("/api/doc/generated").WithTags("doc.generated_documents");
        Tag(documents.MapPost("/{id:guid}/send", (Guid id, IDocumentDeliveries s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(new { sent = await s.SendAsync(id, ct).ConfigureAwait(false) }))), "record_action", "doc.generated_documents", PrintPermissions.Send);
        Tag(documents.MapPost("/{id:guid}/sign", (Guid id, IDocumentDeliveries s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await s.SignAsync(id, ct).ConfigureAwait(false)))), "record_action", "doc.generated_documents", PrintPermissions.Sign);

        var printers = app.MapGroup("/api/doc/printers").WithTags("doc.printers");
        Tag(printers.MapGet("/", (IPrintService s, CancellationToken ct) => RunAsync(async () => Results.Ok(new { items = await s.PrintersAsync(ct).ConfigureAwait(false) }))),
            "catalog", "doc.printers", PrintPermissions.PrintersRead);
        Tag(printers.MapPost("/", (PrinterWrite body, IPrintService s, CancellationToken ct) => RunAsync(async () =>
        {
            var view = await s.AddPrinterAsync(body, ct).ConfigureAwait(false);
            return Results.Created("/api/doc/printers/" + view.Id, view);
        })), "create", "doc.printers", PrintPermissions.PrintersManage);
        Tag(printers.MapPut("/{id:guid}", (Guid id, PrinterWrite body, IPrintService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ChangePrinterAsync(id, body, ct).ConfigureAwait(false)))),
            "record_action", "doc.printers", PrintPermissions.PrintersManage);

        var jobs = app.MapGroup("/api/doc/print-jobs").WithTags("doc.print_jobs");
        Tag(jobs.MapGet("/", (string? status, int? offset, int? limit, IPrintService s, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(new { items = await s.JobsAsync(status, offset ?? 0, limit ?? 50, ct).ConfigureAwait(false) }))), "catalog", "doc.print_jobs", PrintPermissions.JobsRead);
        Tag(jobs.MapPost("/", (PrintRequest body, IPrintService s, CancellationToken ct) => RunAsync(async () => Results.Ok(new { items = await s.PrintAsync(body, ct).ConfigureAwait(false) }))),
            "create", "doc.print_jobs", PrintPermissions.JobsCreate);
        Tag(jobs.MapPost("/{id:guid}/cancel", (Guid id, IPrintService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.CancelAsync(id, ct).ConfigureAwait(false)))),
            "record_action", "doc.print_jobs", PrintPermissions.JobsCreate);
        Tag(jobs.MapPost("/{id:guid}/reprint", (Guid id, ReprintRequest body, IPrintService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ReprintAsync(id, body, ct).ConfigureAwait(false)))),
            "record_action", "doc.print_jobs", PrintPermissions.JobsCreate);

        var agent = app.MapGroup("/api/doc/print-agent/jobs").WithTags("doc.print_jobs");
        Tag(agent.MapPost("/claim", (IPrintService s, CancellationToken ct) => RunAsync(async () =>
            await s.ClaimAsync(ct).ConfigureAwait(false) is { } job ? Results.Ok(job) : Results.NoContent())), "create", "doc.print_jobs", PrintPermissions.Agent)
            .WithMetadata(new ApiClientEndpointMetadata(PrintPermissions.Agent));
        Tag(agent.MapGet("/{id:guid}/content", (Guid id, IPrintService s, CancellationToken ct) => RunAsync(async () =>
        {
            var content = await s.ContentAsync(id, ct).ConfigureAwait(false);
            return Results.File(content.Content, content.ContentType, content.FileName);
        })), "record_action", "doc.print_jobs", PrintPermissions.Agent).WithMetadata(new ApiClientEndpointMetadata(PrintPermissions.Agent));
        Tag(agent.MapPost("/{id:guid}/result", (Guid id, AgentResult body, IPrintService s, CancellationToken ct) => RunAsync(async () =>
        {
            await s.ReportAsync(id, body, ct).ConfigureAwait(false);
            return Results.NoContent();
        })), "record_action", "doc.print_jobs", PrintPermissions.Agent).WithMetadata(new ApiClientEndpointMetadata(PrintPermissions.Agent));
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (DocumentException ex)
        {
            return Results.Problem(statusCode: ex.Status, title: ex.Message);
        }
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));
}
