using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.SelfService;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.SelfService;

/// <summary>
/// The manager portal, the workspaces and client availability (slice S1.26b; FR-HRM-SSP-02, -03, -10, GHR-09, GHR-12). One set of endpoints for every client: nothing here reads the
/// client the caller uses. The people a manager sees are the data scope of their role; a request made for one of them records the signed-in manager as the acting user and never
/// takes effect without a second person (FR-XM-32).
/// </summary>
public static class TeamEndpoints
{
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmTeamEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/team/members", async (string? search, int? page, int? pageSize, ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.MembersAsync(search, page ?? 1, pageSize ?? 25, ct).ConfigureAwait(false))),
            "catalog", "hrm.team", SelfServicePermissions.TeamRead);
        Tag(app.MapGet("/api/hrm/team/today", async (string? status, int? page, int? pageSize, ITeamDay s, CancellationToken ct) => PersonEndpoints.Answer(await s.TodayAsync(status, page ?? 1, pageSize ?? 25, ct).ConfigureAwait(false))),
            "catalog", "hrm.team", SelfServicePermissions.TeamRead);
        Tag(app.MapGet("/api/hrm/team/calendar", async (DateOnly? from, DateOnly? to, ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.CalendarAsync(from, to, ct).ConfigureAwait(false))),
            "catalog", "hrm.team", SelfServicePermissions.TeamRead);
        Tag(app.MapGet("/api/hrm/team/requests", async (ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestsAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.team", SelfServicePermissions.TeamRead);
        Tag(app.MapGet("/api/hrm/team/service-kinds", async (ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.TeamServiceKindsAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.team", SelfServicePermissions.TeamRequest);
        Tag(app.MapGet("/api/hrm/team/{employmentId:guid}/change-rules", async (Guid employmentId, ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.RulesAsync(employmentId, ct).ConfigureAwait(false))),
            "record_action", "hrm.team", SelfServicePermissions.TeamRequest);
        Tag(app.MapPost("/api/hrm/team/{employmentId:guid}/change-requests", async (Guid employmentId, TeamChangeInput body, ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestChangeAsync(employmentId, body, ct).ConfigureAwait(false))),
            "record_action", "hrm.team", SelfServicePermissions.TeamRequest);
        Tag(app.MapPost("/api/hrm/team/{employmentId:guid}/service-requests", async (Guid employmentId, TeamServiceInput body, ITeamPortal s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestServiceAsync(employmentId, body, ct).ConfigureAwait(false))),
            "record_action", "hrm.team", SelfServicePermissions.TeamRequest);

        Tag(app.MapGet("/api/hrm/workspaces/{workspace}", async (string workspace, string? source, int? page, int? pageSize, IWorkspaceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReadAsync(workspace, source, page ?? 1, pageSize ?? 25, ct).ConfigureAwait(false))), "catalog", "hrm.workspaces", SelfServicePermissions.WorkspaceHr);
        Tag(app.MapGet("/api/hrm/workspaces/hr/workforce", async (IWorkforceTiles s, CancellationToken ct) => PersonEndpoints.Answer(await s.ReadAsync(ct).ConfigureAwait(false))), "catalog", "hrm.workspaces", SelfServicePermissions.WorkspaceHr);
        Tag(app.MapGet("/api/hrm/me/functions", async (IWorkspaceService s, CancellationToken ct) => PersonEndpoints.Answer(await s.FunctionsAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
