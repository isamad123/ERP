using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Trails;
using Erp.Kernel.Contracts.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Trails;

/// <summary>
/// Work-time trails under <c>/api/hrm/trails</c> (slice S1.81b, CR-199 Part B), licence <c>hrm.field_trails</c>. The phone's one way in is the mobile command <c>hrm.trail.points</c>. Every
/// endpoint checks its permission, scope and gates in its service. A position is only in the answers to the person themselves, to HR's one-day look and, as far as the company's
/// rules show the role, to a supervisor (R-1949). A support grant never reaches any of them.
/// </summary>
public static class TrailEndpoints
{
    private const string Base = "/api/hrm/trails";

    private static readonly EntitlementMetadata Licence = new(TrailNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmTrailEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The person themselves
        Tag(app.MapGet(Base + "/my", async ([FromQuery] Guid? companyId, [FromQuery] string? language, ITrailNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(companyId, language, ct).ConfigureAwait(false))), "catalog", "hrm.trail_notices", AttendancePermissions.Punch);
        Tag(app.MapPost(Base + "/my/decision", async (TrailDecisionWrite body, ITrailNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_acknowledgements", AttendancePermissions.Punch);
        Tag(app.MapGet(Base + "/my/day", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? date, ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(companyId, date, ct).ConfigureAwait(false))), "catalog", "hrm.trail_points", AttendancePermissions.Punch);
        Tag(app.MapPost(Base + "/points", async (TrailBatch body, ITrailIngestion s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ReceiveAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_points", AttendancePermissions.Punch)
            .WithMetadata(new MobileCommandMetadata(TrailNames.PointsCommand));

        // The company's rules and notice
        Tag(app.MapGet(Base + "/policy", async ([FromQuery] Guid? companyId, ITrailPolicyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.trail_policies", TrailPermissions.Configure);
        Tag(app.MapPost(Base + "/policy", async (TrailPolicyWrite body, ITrailPolicyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_policies", TrailPermissions.Configure);
        Tag(app.MapGet(Base + "/notices", async ([FromQuery] Guid? companyId, ITrailNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.trail_notices", TrailPermissions.Configure);
        Tag(app.MapPost(Base + "/notices", async (TrailNoticeWrite body, ITrailNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_notices", TrailPermissions.Configure);
        Tag(app.MapPost(Base + "/notices/publish", async (TrailNoticePublish body, ITrailNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_notices", TrailPermissions.Configure);

        // Who may be recorded
        Tag(app.MapGet(Base + "/assignments", async ([FromQuery] Guid? companyId, [FromQuery] bool? includeEnded, ITrailAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, includeEnded == true, ct).ConfigureAwait(false))), "catalog", "hrm.trail_assignments", TrailPermissions.Assign);
        Tag(app.MapPost(Base + "/assignments/preview", async (TrailAssignmentWrite body, ITrailAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_assignments", TrailPermissions.Assign);
        Tag(app.MapPost(Base + "/assignments", async (TrailAssignmentWrite body, ITrailAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_assignments", TrailPermissions.Assign);
        Tag(app.MapPost(Base + "/assignments/{id:guid}/change", async (Guid id, TrailAssignmentWrite body, ITrailAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.trail_assignments", TrailPermissions.Assign);
        Tag(app.MapPost(Base + "/assignments/{id:guid}/end", async (Guid id, TrailAssignmentEnd body, ITrailAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.trail_assignments", TrailPermissions.Assign);

        // Looking
        Tag(app.MapGet(Base + "/people", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? date, ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PeopleAsync(companyId, date, ct).ConfigureAwait(false))), "catalog", "hrm.trail_assignments", TrailPermissions.ReadTeam);
        Tag(app.MapGet(Base + "/team", async ([FromQuery] Guid? employmentId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? purpose, ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TeamAsync(new TrailTeamQuery(employmentId, from, to, purpose), ct).ConfigureAwait(false))), "record_action", "hrm.trail_points", TrailPermissions.ReadTeam);
        Tag(app.MapGet(Base + "/person", async ([FromQuery] Guid? employmentId, [FromQuery] DateOnly? date, [FromQuery] string? purpose, ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PersonAsync(new TrailDayQuery(employmentId, date, purpose), ct).ConfigureAwait(false))), "record_action", "hrm.trail_points", TrailPermissions.Read);
        Tag(app.MapGet(Base + "/use", async (ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UseAsync(ct).ConfigureAwait(false))), "catalog", "hrm.trail_use_acknowledgements", TrailPermissions.Read);
        Tag(app.MapPost(Base + "/use/acknowledge", async (TrailUseAcknowledge body, ITrailViews s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeUseAsync(body, ct).ConfigureAwait(false))), "create", "hrm.trail_use_acknowledgements", TrailPermissions.Read);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Licence);
}
