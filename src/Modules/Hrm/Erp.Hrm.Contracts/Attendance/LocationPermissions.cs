namespace Erp.Hrm.Contracts.Attendance;

/// <summary>
/// Permissions of location capture, notices and exceptions (slice S1.64b; FR-HRM-ATT-43, -61, -62, PRV-06). The employee's own phone punch, notice, acknowledgement,
/// locations and exceptions use <see cref="AttendancePermissions.Punch"/>; reviews are decided through the workflow (document type
/// <see cref="LocationNames.ExceptionDocumentType"/>); reading notices is the generated read of <c>hrm.location_notices</c>.
/// </summary>
public static class LocationPermissions
{
    public const string NoticesRead = "hrm.location_notices.read";
    public const string NoticesManage = "hrm.location_notices.manage";
    public const string IndicatorsRead = "hrm.location_indicators.read";
    public const string ExceptionsRead = "hrm.attendance_exceptions.read";

    /// <summary>
    /// Accept or reject an open location exception that has no running review (route none, a review cancelled by an administrator, or one returned and not answered;
    /// review S1.64b M1, R-875 as amended): never one's own punch (FR-XM-32), within the data scope of this grant.
    /// </summary>
    public const string ExceptionsDecide = "hrm.attendance_exceptions.decide";

    /// <summary>The hand-written codes of the HR permission manifest.</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [NoticesManage, IndicatorsRead, ExceptionsDecide];
}

/// <summary>Codes location capture shares with the kernel, the workflow, the notifications and the web (slice S1.64b).</summary>
public static class LocationNames
{
    /// <summary>The phone punch command of HR's mobile manifest (<c>Access/mobile-commands.json</c>).</summary>
    public const string PunchCommand = "hrm.attendance.mobile_punch";

    /// <summary>The source of a phone punch (<c>hrm.attendance_events.source</c>).</summary>
    public const string MobileSource = "mobile";

    public const string ExceptionDocumentType = "hrm.location_exception";

    /// <summary>The attachment owner type of an exception's proof files (the exception row).</summary>
    public const string ExceptionOwnerType = "hrm.attendance_exceptions";

    public const string PositionPurpose = "hrm.location_evidence.position";

    public const string ExceptionRaised = "hrm.location.exception_raised";
    public const string ExceptionDecided = "hrm.location.exception_decided";
    public const string NoticePublished = "hrm.location.notice_published";
    public const string AggregateType = "hrm.attendance_exceptions";
}
