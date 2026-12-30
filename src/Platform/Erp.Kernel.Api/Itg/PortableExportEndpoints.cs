using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Access;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Itg;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Itg;

/// <summary>The body of a portable export request.</summary>
public sealed record PortableExportRequestBody(string? Reason);

/// <summary>A role for the person who shall make the full copy of a closed customer (G19, R-3724).</summary>
public sealed record CopyRightBody(string? User, Guid? RoleId, string? Reason);

/// <summary>"We have received the copy" (G19): the person ticked that they read what it does not hold.</summary>
public sealed record PortableExportReceivedBody(bool LeftOutRead);

/// <summary>
/// The portable tenant export (slice S1.74b2, FR-ADM-DAT-09, R-1518), under <c>/api/itg/portable-exports</c>: ask (a second person approves), list, one and download a part.
/// All of it needs <see cref="PortableExportPermissions.Manage"/> and works in a read-only or locked licence, as an exit must. Error titles are localization keys.
/// </summary>
public static class PortableExportEndpoints
{
    private const string Resource = "itg.portable_exports";

    public static IEndpointRouteBuilder MapPortableExportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/api/itg/portable-exports").WithTags(Resource);
        Tag(g.MapPost("/", (PortableExportRequestBody body, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Accepted(null, await s.RequestAsync(body.Reason, ct).ConfigureAwait(false)))), "create");
        // The exit path must be open when the licence is read-only or locked, so this one held kind has its own approval (review M2); the generic approval stays closed then.
        Tag(g.MapPost("/approvals/{requestId:guid}/approve", (Guid requestId, PortableExportRequestBody body, IPortableExportService s, IMakerCheckerService held, CancellationToken ct) => RunAsync(async () =>
        {
            await s.RequireRequestAsync(requestId, ct).ConfigureAwait(false);
            return await AccessEndpoints.Answer(held.ApproveAsync(requestId, body.Reason, ct)).ConfigureAwait(false);
        })), "record_action");
        // The general list of waiting changes is closed when the licence is locked; this one shows this kind only (S1.74d3, review H2).
        Tag(g.MapGet("/waiting", (IPortableExportService s, IMakerCheckerService held, CancellationToken ct) => RunAsync(async () =>
        {
            await s.RequireReaderAsync(ct).ConfigureAwait(false);
            var pending = await held.PendingAsync(PortableExportCodes.HeldKind, ct).ConfigureAwait(false);
            PortableExportWaiting Of(ChangeRequestView c, bool mine) => new(c.Id, c.RequestedByName, c.Reason, c.RequestedAt, mine, !mine && c.CanApprove, mine ? null : c.ApproveProblem);
            return Results.Ok(pending.ToDecide.Select(c => Of(c, false)).Concat(pending.Mine.Select(c => Of(c, true))).ToList());
        })), "catalog");
        // G19 (R-3374): a customer who leaves says here that the copy was received or is not wanted; without it nothing of theirs is deleted.
        Tag(g.MapGet("/closing", (ICustomerClosing s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/declined", (PortableExportRequestBody body, ICustomerClosing s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.DeclinedAsync(body.Reason, ct).ConfigureAwait(false)))), "create");
        Tag(g.MapPost("/{id:guid}/received", (Guid id, PortableExportReceivedBody body, ICustomerClosing s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ReceivedAsync(id, body.LeftOutRead, ct).ConfigureAwait(false)))), "record_action");
        // G19 (R-3724): a full copy needs a person with the HR and payroll roles, and the pages for users and approvals of a closed customer do not open.
        Tag(g.MapGet("/rights", (ICopyRights s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/rights", (CopyRightBody body, ICopyRights s, CancellationToken ct) => RunAsync(() => AccessEndpoints.Answer(s.GiveAsync(body.User, body.RoleId, body.Reason, ct)))), "create");
        Tag(g.MapPost("/rights/{requestId:guid}/approve", (Guid requestId, PortableExportRequestBody body, ICopyRights s, CancellationToken ct) => RunAsync(() => AccessEndpoints.Answer(s.ApproveAsync(requestId, body.Reason, ct)))), "record_action");
        Tag(g.MapGet("/", (IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)))), "catalog");
        Tag(g.MapPost("/{id:guid}/start", (Guid id, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Accepted(null, await s.StartAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}", (Guid id, IPortableExportService s, CancellationToken ct) => RunAsync(async () => Results.Ok(await s.GetAsync(id, ct).ConfigureAwait(false)))), "record_action");
        Tag(g.MapGet("/{id:guid}/parts/{part:int}", (Guid id, int part, IPortableExportService s, CancellationToken ct) => RunAsync(async () =>
        {
            var file = await s.DownloadAsync(id, part, ct).ConfigureAwait(false);
            return Results.File(file.Content, "application/zip", file.FileName);
        })).WithMetadata(new DeviceGateMetadata(MobileCodes.PayFunction)), "record_action"); // R-2626
        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (PortableExportException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.ErrorKey);
        }
        catch (ExportException)
        {
            // A part that is missing or was destroyed.
            return Results.Problem(statusCode: StatusCodes.Status410Gone, title: "errors.portable_export.expired");
        }
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, Resource, PortableExportPermissions.Manage), new AllowedWhenReadOnlyMetadata(), new AllowedWhenLockedMetadata());
}
