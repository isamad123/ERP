using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// A punch from the phone app (slice S1.64b Build items 7 to 9; FR-HRM-ATT-45 to -49): the company (only to choose among the caller's own employments), the punch,
/// what the phone reported about its position (<c>ok</c> with latitude, longitude and accuracy, <c>unavailable</c> or <c>services_disabled</c>), whether the phone's
/// location provider said the position was faked, whether it was captured without a connection, and the employee's reason. The capture time, the phone's clock and
/// the idempotency key come from the S1.61 receipt headers, never from the body.
/// </summary>
public sealed record LocationPunch(
    Guid? CompanyId,
    string? Direction,
    string? LocationStatus,
    decimal? Latitude,
    decimal? Longitude,
    decimal? AccuracyM,
    bool? MockLocation,
    bool? Offline,
    string? Reason);

/// <summary>
/// The capture of a phone punch (slice S1.64b Build item 7; R-870, R-881): it resolves the <c>attendance_location</c> policy as of the capture date, the person's sites of
/// that day with their boundaries in force, judges the position with the accuracy rule, and writes the event (through <c>IAttendanceEventStore</c>), the evidence
/// and the exception with its review in one transaction with the S1.61 receipt. Answers accepted, accepted with a flag, in review, or refused with a key and the
/// distance. Never logs or answers a boundary; answers the caller's own position only as the caller sent it.
/// </summary>
public interface IAttendanceLocationCapture
{
    Task<PeopleResult> CaptureAsync(LocationPunch punch, CancellationToken cancellationToken);
}

/// <summary>
/// Field-duty assignments of mode D (FR-HRM-ATT-39): whether a position at an instant lies within an assignment of the employment. S1.67 builds the assignments; until then
/// the registered answer is that there is none, so mode D punches outside the person's sites are flagged for review (the spec's rule outside an assignment).
/// </summary>
public interface IFieldDutyAssignments
{
    Task<bool> CoversAsync(Guid employmentId, DateTimeOffset at, GeoPoint? position, CancellationToken cancellationToken);
}

/// <summary>A new version of a company's location notice: one text per language (ATT-43, PRV-06).</summary>
public sealed record LocationNoticeWrite(Guid? CompanyId, IReadOnlyList<LocationNoticeText>? Texts);

public sealed record LocationNoticeText(string? Language, string? Title, string? Body);

/// <summary>Publishing a draft version, or acknowledging the current one (the version and the language shown).</summary>
public sealed record LocationNoticeAction(Guid? CompanyId, int? VersionNo, string? Language = null);

/// <summary>
/// The location notice (slice S1.64b Build item 12; FR-HRM-ATT-43, PRV-06): HR drafts a version in each language and publishes it (the version before is superseded and
/// everyone is asked again); the employee reads the current one in their language and acknowledges it before the first punch with a position.
/// </summary>
public interface ILocationNoticeService
{
    Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> DraftAsync(LocationNoticeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> PublishAsync(LocationNoticeAction action, CancellationToken cancellationToken);

    /// <summary>The caller's current notice in their language and whether they acknowledged it.</summary>
    Task<PeopleResult> MineAsync(Guid? companyId, string? language, CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeAsync(LocationNoticeAction action, CancellationToken cancellationToken);
}

/// <summary>A filter of the caller's own phone punches (ATT-63, -79).</summary>
public sealed record OwnLocationQuery(Guid? CompanyId, DateOnly? From, DateOnly? To);

/// <summary>The employee's answer to a returned review: a new reason (the proof files are attached to the exception through <c>/api/doc/attachments</c>).</summary>
public sealed record LocationExceptionResubmit(string? Reason, long? RowVersion);

/// <summary>HR's decision of an open location exception without a running review: <c>accept</c> or <c>reject</c> (review S1.64b M1).</summary>
public sealed record LocationExceptionDecide(string? Decision, long? RowVersion);

/// <summary>A filter of the advisory indicators (ATT-62).</summary>
public sealed record LocationIndicatorQuery(Guid? CompanyId);

/// <summary>
/// The employee's own location record and exceptions, the answer to a returned review, and HR's advisory indicators (slice S1.64b Build items 10 to 12; FR-HRM-ATT-56,
/// -62, -63, -79). Reviews are decided through the workflow; the decision changes the day's result only (ATT-60).
/// </summary>
public interface ILocationExceptionService
{
    /// <summary>The caller's own phone punches with the verdicts and their own positions (ATT-79), access-logged.</summary>
    Task<PeopleResult> MyLocationsAsync(OwnLocationQuery query, CancellationToken cancellationToken);

    /// <summary>The caller's own location exceptions with their state and decisions (ATT-63).</summary>
    Task<PeopleResult> MyExceptionsAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> ResubmitAsync(Guid exceptionId, LocationExceptionResubmit resubmit, CancellationToken cancellationToken);

    /// <summary>
    /// HR accepts or rejects an open location exception whose review is not running (none started, cancelled by an administrator, or returned and not answered), with
    /// the same effect as the review's end (review S1.64b M1). Never the caller's own punch; within the data scope of <c>hrm.attendance_exceptions.decide</c>.
    /// </summary>
    Task<PeopleResult> DecideAsync(Guid exceptionId, LocationExceptionDecide decide, CancellationToken cancellationToken);

    /// <summary>People and sites with repeated location exceptions in the window (advisory only, ATT-62).</summary>
    Task<PeopleResult> IndicatorsAsync(LocationIndicatorQuery query, CancellationToken cancellationToken);
}

/// <summary>A policy draft to try against stored punches: a version of <c>attendance_location</c> (a draft or any other) or parameters typed in, the company and the days back.</summary>
public sealed record LocationSimulation(Guid? CompanyId, Guid? PolicyVersionId, JsonElement? Parameters, int? Days);

/// <summary>
/// The simulator of a location policy change (slice S1.64b, R-801; FR-HRM-ATT-42): every stored phone punch of the company in the last days is judged again under the
/// draft with the boundaries in force on its day; the answer counts the results that would change, by verdict and outcome, with no coordinate and no name. Read only.
/// </summary>
public interface ILocationSimulator
{
    Task<PeopleResult> SimulateAsync(LocationSimulation simulation, CancellationToken cancellationToken);
}
