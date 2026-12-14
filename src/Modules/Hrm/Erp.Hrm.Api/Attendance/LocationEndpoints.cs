using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Policies;
using Erp.Kernel.Contracts.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Attendance;

/// <summary>
/// Location capture, notices, exceptions and the simulator (slice S1.64b Build items 7 to 12; FR-HRM-ATT-36 to -66, -79, PRV-06) under <c>/api/hrm/attendance</c>. The phone
/// punch is the mobile command <c>hrm.attendance.mobile_punch</c> (sent with <c>Idempotency-Key</c> through the S1.61 receipt filter). Every endpoint checks its permission
/// and scope in its service; answers are as for the person endpoints. No answer carries a boundary, and a position only to the person it belongs to.
/// </summary>
public static class LocationEndpoints
{
    private const string Base = "/api/hrm/attendance";

    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmLocationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Capture (mobile command)
        Tag(app.MapPost(Base + "/mobile-punches", async (LocationPunch body, IAttendanceLocationCapture s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CaptureAsync(body, ct).ConfigureAwait(false))), "create", "hrm.attendance_events", AttendancePermissions.Punch)
            .WithMetadata(new MobileCommandMetadata(LocationNames.PunchCommand));

        // The employee's notice, record and exceptions
        Tag(app.MapGet(Base + "/location-notice", async ([FromQuery] Guid? companyId, [FromQuery] string? language, ILocationNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(companyId, language, ct).ConfigureAwait(false))), "catalog", "hrm.location_notices", AttendancePermissions.Punch);
        Tag(app.MapPost(Base + "/location-notice/acknowledge", async (LocationNoticeAction body, ILocationNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(body, ct).ConfigureAwait(false))), "create", "hrm.location_acknowledgements", AttendancePermissions.Punch);
        Tag(app.MapGet(Base + "/my-locations", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, ILocationExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyLocationsAsync(new OwnLocationQuery(companyId, from, to), ct).ConfigureAwait(false))), "catalog", "hrm.location_evidence", AttendancePermissions.Punch);
        Tag(app.MapGet(Base + "/my-location-exceptions", async ([FromQuery] Guid? companyId, ILocationExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyExceptionsAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.attendance_exceptions", AttendancePermissions.Punch);
        Tag(app.MapPost(Base + "/location-exceptions/{id:guid}/resubmit", async (Guid id, LocationExceptionResubmit body, ILocationExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResubmitAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_exceptions", AttendancePermissions.Punch);
        // Review S1.64b M1: HR decides an open location exception whose review does not run (never one's own).
        Tag(app.MapPost(Base + "/location-exceptions/{id:guid}/decide", async (Guid id, LocationExceptionDecide body, ILocationExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.attendance_exceptions", LocationPermissions.ExceptionsDecide);

        // HR: notices, indicators, simulator
        Tag(app.MapGet(Base + "/location-notices", async ([FromQuery] Guid? companyId, ILocationNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.location_notices", LocationPermissions.NoticesRead);
        Tag(app.MapPost(Base + "/location-notices", async (LocationNoticeWrite body, ILocationNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DraftAsync(body, ct).ConfigureAwait(false))), "create", "hrm.location_notices", LocationPermissions.NoticesManage);
        Tag(app.MapPost(Base + "/location-notices/publish", async (LocationNoticeAction body, ILocationNoticeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PublishAsync(body, ct).ConfigureAwait(false))), "create", "hrm.location_notices", LocationPermissions.NoticesManage);
        Tag(app.MapGet(Base + "/location-indicators", async ([FromQuery] Guid? companyId, ILocationExceptionService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IndicatorsAsync(new LocationIndicatorQuery(companyId), ct).ConfigureAwait(false))), "catalog", "hrm.attendance_exceptions", LocationPermissions.IndicatorsRead);
        Tag(app.MapPost(Base + "/location-policy/simulate", async (LocationSimulation body, ILocationSimulator s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SimulateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.policy_versions", PolicyPermissions.Manage);
        return app;
    }

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
