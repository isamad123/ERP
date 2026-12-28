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
        // S1.64c: the map, the executive summary, the evidence of one punch, the acceptable use, the purpose register and its DPIA document.
        Tag(app.MapGet(Base + "/location-map", async ([AsParameters] MapParameters p, ILocationMapService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MapAsync(new LocationMapQuery(p.CompanyId, p.Date, p.From, p.To, p.SiteId, p.UnitId, p.EmploymentId, p.Precision, p.Purpose), ct).ConfigureAwait(false))),
            "catalog", "hrm.location_evidence", LocationPermissions.MapRead);
        Tag(app.MapGet(Base + "/location-map/summary", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? date, ILocationMapService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SummaryAsync(companyId, date, ct).ConfigureAwait(false))), "catalog", "hrm.location_evidence", LocationPermissions.MapExecutive);
        Tag(app.MapGet(Base + "/location-evidence/{eventId:guid}", async (Guid eventId, [FromQuery] string? purpose, ILocationMapService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EvidenceAsync(eventId, new LocationEvidenceQuery(purpose), ct).ConfigureAwait(false))), "record_action", "hrm.location_evidence", LocationPermissions.EvidenceRead);
        Tag(app.MapGet(Base + "/location-use", async (ILocationMapService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UseAsync(ct).ConfigureAwait(false))), "catalog", "hrm.location_use_acknowledgements", LocationPermissions.EvidenceRead);
        Tag(app.MapPost(Base + "/location-use/acknowledge", async (LocationUseAcknowledge body, ILocationMapService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeUseAsync(body, ct).ConfigureAwait(false))), "create", "hrm.location_use_acknowledgements", LocationPermissions.EvidenceRead);
        Tag(app.MapGet(Base + "/location-purposes/register", async (ILocationPurposeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RegisterAsync(ct).ConfigureAwait(false))), "catalog", "hrm.location_purposes", LocationPermissions.PurposesRead);
        Wide(app.MapPost(Base + "/location-purposes/suggested", async (ILocationPurposeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddSuggestedAsync(ct).ConfigureAwait(false))), "create", "hrm.location_purposes", LocationPermissions.PurposesManage);
        Wide(app.MapPut(Base + "/location-purposes/{id:guid}", async (Guid id, LocationPurposeWrite body, ILocationPurposeService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.location_purposes", LocationPermissions.PurposesManage);
        Tag(app.MapGet(Base + "/location-purposes/dpia", async ([FromQuery] Guid? companyId, [FromQuery] string? language, ILocationPurposeService s, CancellationToken ct) =>
        {
            var result = await s.DpiaAsync(companyId, language, ct).ConfigureAwait(false);
            return result.Body is Erp.Hrm.Application.Compensation.RewardsFile file ? Results.File(file.Content, "application/pdf", file.FileName) : PersonEndpoints.Answer(result);
        }), "catalog", "hrm.location_purposes", LocationPermissions.PurposesRead);
        // S1.81a (CR-199 Part A): who has a field journey, and the journeys of stops.
        Tag(app.MapGet(Base + "/journey-assignments", async ([FromQuery] Guid? companyId, [FromQuery] bool? includeEnded, IFieldJourneyAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ListAsync(companyId, includeEnded == true, ct).ConfigureAwait(false))), "catalog", "hrm.field_journeys", LocationPermissions.JourneysManage);
        Tag(app.MapPost(Base + "/journey-assignments", async (FieldJourneyWrite body, IFieldJourneyAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", "hrm.field_journeys", LocationPermissions.JourneysManage);
        Tag(app.MapPost(Base + "/journey-assignments/preview", async (FieldJourneyWrite body, IFieldJourneyAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PreviewAsync(body, ct).ConfigureAwait(false))), "create", "hrm.field_journeys", LocationPermissions.JourneysManage);
        Tag(app.MapPost(Base + "/journey-assignments/{id:guid}/change", async (Guid id, FieldJourneyWrite body, IFieldJourneyAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ChangeAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.field_journeys", LocationPermissions.JourneysManage);
        Tag(app.MapPost(Base + "/journey-assignments/{id:guid}/end", async (Guid id, FieldJourneyEnd body, IFieldJourneyAssignmentService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.EndAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.field_journeys", LocationPermissions.JourneysManage);
        Tag(app.MapGet(Base + "/journeys", async ([FromQuery] Guid? employmentId, [FromQuery] DateOnly? date, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
            [FromQuery] string? precision, [FromQuery] string? purpose, IFieldJourneyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.JourneyAsync(new FieldJourneyQuery(employmentId, date, from, to, precision, purpose), ct).ConfigureAwait(false))),
            "record_action", "hrm.location_evidence", LocationPermissions.JourneysRead);
        Tag(app.MapGet(Base + "/journeys/people", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? date, IFieldJourneyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.PeopleAsync(companyId, date, ct).ConfigureAwait(false))), "catalog", "hrm.field_journeys", LocationPermissions.JourneysRead);
        Tag(app.MapGet(Base + "/my-journey", async ([FromQuery] Guid? companyId, [FromQuery] DateOnly? date, IFieldJourneyService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MineAsync(companyId, date, ct).ConfigureAwait(false))), "catalog", "hrm.location_evidence", AttendancePermissions.Punch);
        return app;
    }

    /// <summary>The query of the map (slice S1.64c).</summary>
    internal sealed class MapParameters
    {
        public Guid? CompanyId { get; init; }

        public DateOnly? Date { get; init; }

        public DateOnly? From { get; init; }

        public DateOnly? To { get; init; }

        public Guid? SiteId { get; init; }

        public Guid? UnitId { get; init; }

        public Guid? EmploymentId { get; init; }

        public string? Precision { get; init; }

        public string? Purpose { get; init; }
    }

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string resource, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, resource, permission);

    private static RouteHandlerBuilder Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
