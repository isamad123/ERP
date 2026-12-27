using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Relations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Relations;

/// <summary>
/// Asset custody, bookable resources and consumables (slice S1.72d; FR-HRM-AST-01 to -06), all under <c>/api/hrm/assets</c>. The service checks the permission and ownership; whatever
/// the caller may not see answers 404. Licence key <c>hrm.relations</c> (R-1450).
/// </summary>
public static class AssetEndpoints
{
    private const string Base = "/api/hrm/assets";
    private const string Assets = "hrm.assets";
    private const string Resources = "hrm.resources";
    private const string Issues = "hrm.asset_issues";

    private static readonly EntitlementMetadata Licence = new(CaseNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmAssetEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Types and the register (items 21, 25)
        Tag(app.MapGet(Base + "/types", async ([FromQuery] Guid? companyId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TypesAsync(companyId, ct).ConfigureAwait(false))), "catalog", Assets, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/types", async (AssetTypeWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateTypeAsync(body, ct).ConfigureAwait(false))), "create", Assets, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/types/{id:guid}/retire", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireTypeAsync(id, ct).ConfigureAwait(false))), "record_action", Assets, AssetPermissions.Manage);
        Tag(app.MapGet(Base, async ([FromQuery] Guid? companyId, [FromQuery] string? status, [FromQuery] Guid? typeId, [FromQuery] string? search, [FromQuery] string? waiting, [FromQuery] int? limit, [FromQuery] int? offset, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssetsAsync(companyId, status, typeId, search, waiting, limit, offset, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Assets, AssetPermissions.Issue);
        Tag(app.MapPost(Base, async (AssetWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAssetAsync(body, ct).ConfigureAwait(false))), "create", Assets, AssetPermissions.Manage);
        Tag(app.MapGet(Base + "/{id:guid}", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Assets, AssetPermissions.Issue);
        Tag(app.MapPut(Base + "/{id:guid}", async (Guid id, AssetWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAssetAsync(id, body, ct).ConfigureAwait(false))), "record_action", Assets, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/{id:guid}/retire", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireAssetAsync(id, ct).ConfigureAwait(false))), "record_action", Assets, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/import", async ([FromQuery] Guid? companyId, [FromBody] List<AssetWrite> rows, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ImportAsync(companyId, rows, ct).ConfigureAwait(false))), "create", Assets, AssetPermissions.Manage);
        Tag(app.MapGet(Base + "/export", async ([FromQuery] Guid? companyId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExportAsync(companyId, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "catalog", Assets, AssetPermissions.Manage);
        Tag(app.MapGet(Base + "/migration-template", async (IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MigrationTemplateAsync(ct).ConfigureAwait(false))), "catalog", Assets, AssetPermissions.Manage);
        Tag(app.MapGet(Base + "/link-report", async ([FromQuery] Guid? companyId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LinkReportAsync(companyId, ct).ConfigureAwait(false))), "catalog", Assets, AssetPermissions.Manage);

        // Issue, return, acknowledgement (item 22)
        Tag(app.MapPost(Base + "/{id:guid}/issue", async (Guid id, AssetIssueWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IssueAsync(id, body, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.Issue);
        Tag(app.MapPost(Base + "/issues/{id:guid}/return", async (Guid id, AssetReturnWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReturnAsync(id, body, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.Issue);
        Tag(app.MapPost(Base + "/issues/{id:guid}/lost", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MarkLostAsync(id, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.Issue);
        Tag(app.MapGet(Base + "/employments/{id:guid}", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EmploymentAssetsAsync(id, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.Issue);
        Tag(app.MapGet(Base + "/my", async (IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyAssetsAsync(ct).ConfigureAwait(false))), "catalog", Issues, AssetPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/my/{id:guid}/acknowledge", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.ReadOwn);
        Tag(app.MapPost(Base + "/my/{id:guid}/return-request", async (Guid id, AssetReturnAsk body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestReturnAsync(id, body, ct).ConfigureAwait(false))), "record_action", Issues, AssetPermissions.ReadOwn); // S1.71c

        // Resources and bookings (item 24)
        Tag(app.MapGet(Base + "/resources", async ([FromQuery] Guid? companyId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResourcesAsync(companyId, ct).ConfigureAwait(false))), "catalog", Resources, AssetPermissions.Book);
        Tag(app.MapPost(Base + "/resources", async (ResourceWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateResourceAsync(body, ct).ConfigureAwait(false))), "create", Resources, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/resources/{id:guid}/retire", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RetireResourceAsync(id, ct).ConfigureAwait(false))), "record_action", Resources, AssetPermissions.Manage);
        Tag(app.MapGet(Base + "/resources/{id:guid}/bookings", async (Guid id, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BookingsAsync(id, from, to, ct).ConfigureAwait(false))), "record_action", Resources, AssetPermissions.Book);
        Tag(app.MapPost(Base + "/resources/{id:guid}/bookings", async (Guid id, BookingWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BookAsync(id, body, ct).ConfigureAwait(false))), "record_action", Resources, AssetPermissions.Book);
        Tag(app.MapPost(Base + "/bookings/{id:guid}/cancel", async (Guid id, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelBookingAsync(id, ct).ConfigureAwait(false))), "record_action", Resources, AssetPermissions.Book);
        Tag(app.MapGet(Base + "/my-bookings", async (IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyBookingsAsync(ct).ConfigureAwait(false))), "catalog", Resources, AssetPermissions.Book);

        // Consumables (item 24)
        Tag(app.MapGet(Base + "/entitlements", async ([FromQuery] Guid? companyId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EntitlementsAsync(companyId, ct).ConfigureAwait(false))), "catalog", Assets, AssetPermissions.Issue);
        Tag(app.MapPut(Base + "/entitlements", async (EntitlementWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetEntitlementAsync(body, ct).ConfigureAwait(false))), "create", Assets, AssetPermissions.Manage);
        Tag(app.MapPost(Base + "/consumables/issue", async (ConsumableIssueWrite body, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IssueConsumableAsync(body, ct).ConfigureAwait(false))), "create", Assets, AssetPermissions.Issue);
        Tag(app.MapGet(Base + "/consumables/{employmentId:guid}", async (Guid employmentId, IAssetService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ConsumablesOfAsync(employmentId, ct).ConfigureAwait(false))), "record_action", Assets, AssetPermissions.ReadOwn);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}
