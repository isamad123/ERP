using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Attendance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Attendance;

/// <summary>
/// Attendance sites, geo-fences and applicability (slice S1.64a Build items 2 to 5; FR-HRM-ATT-23 to -34) under <c>/api/hrm/attendance</c>. Every endpoint checks its
/// permission and the company scope in its service; answers are as for the person endpoints. A fence's boundary is answered only to fence readers and never logged.
/// </summary>
public static class SiteEndpoints
{
    private const string Base = "/api/hrm/attendance";

    // Attendance belongs to the HR core feature, as every other attendance endpoint (FR-KRN-ENT-03).
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmSiteEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Sites
        Tag(app.MapGet(Base + "/sites", async (Guid? companyId, string? status, string? kind, int? page, int? pageSize, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(new SiteQuery(companyId, status, kind, page ?? 1, pageSize ?? 50), ct).ConfigureAwait(false))),
            "catalog", "hrm.attendance_sites", SitePermissions.SitesRead);
        Tag(app.MapGet(Base + "/sites/address-search", async (string? q, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddressSearchAsync(q, ct).ConfigureAwait(false))), "catalog", "hrm.geo_fences", SitePermissions.FencesManage);
        Tag(app.MapGet(Base + "/sites/{id:guid}", async (Guid id, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_sites", SitePermissions.SitesRead);
        Tag(app.MapPost(Base + "/sites", async (SiteWrite body, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.attendance_sites", SitePermissions.SitesManage);
        Tag(app.MapPut(Base + "/sites/{id:guid}", async (Guid id, SiteWrite body, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_sites", SitePermissions.SitesManage);
        Tag(app.MapPost(Base + "/sites/{id:guid}/activate", async (Guid id, SiteAction body, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ActivateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_sites", SitePermissions.SitesManage);
        Tag(app.MapPost(Base + "/sites/{id:guid}/deactivate", async (Guid id, SiteAction body, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeactivateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_sites", SitePermissions.SitesManage);
        Tag(app.MapPost(Base + "/sites/{id:guid}/archive", async (Guid id, SiteAction body, ISiteService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ArchiveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_sites", SitePermissions.SitesManage);

        // Fences
        Tag(app.MapPost(Base + "/sites/{id:guid}/fences", async (Guid id, FenceWrite body, IFenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.geo_fences", SitePermissions.FencesManage);
        Tag(app.MapPost(Base + "/fences/{id:guid}/withdraw", async (Guid id, FenceAction body, IFenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.geo_fences", SitePermissions.FencesManage);
        Tag(app.MapPost(Base + "/fences/check", async (FenceCheck body, IFenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CheckAsync(body, ct).ConfigureAwait(false))), "catalog", "hrm.geo_fences", SitePermissions.FencesManage);
        Tag(app.MapPost(Base + "/fences/read-file", async (GeoFileRead body, IFenceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReadFileAsync(body, ct).ConfigureAwait(false))), "catalog", "hrm.geo_fences", SitePermissions.FencesManage);

        // Applicability
        Tag(app.MapPost(Base + "/sites/{id:guid}/applicability", async (Guid id, ApplicabilityWrite body, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.site_applicability", SitePermissions.ApplicabilityManage);
        Tag(app.MapPost(Base + "/site-applicability/{id:guid}/end", async (Guid id, ApplicabilityAction body, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.site_applicability", SitePermissions.ApplicabilityManage);
        Tag(app.MapPost(Base + "/site-applicability/{id:guid}/remove", async (Guid id, ApplicabilityAction body, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RemoveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.site_applicability", SitePermissions.ApplicabilityManage);
        Tag(app.MapPost(Base + "/site-applicability/preview", async (ApplicabilityPreview body, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))), "catalog", "hrm.site_applicability", SitePermissions.ApplicabilityManage);
        Tag(app.MapGet(Base + "/sites/{id:guid}/employees", async (Guid id, DateOnly? asOf, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EmployeesAsync(id, asOf, ct).ConfigureAwait(false))), "record_action", "hrm.site_applicability", SitePermissions.ApplicabilityRead);
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/attendance-sites", async (Guid id, DateOnly? asOf, ISiteApplicabilityService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SitesOfAsync(id, asOf, ct).ConfigureAwait(false))), "record_action", "hrm.site_applicability", SitePermissions.ApplicabilityRead);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
