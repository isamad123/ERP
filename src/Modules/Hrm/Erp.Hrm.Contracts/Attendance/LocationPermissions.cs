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

    /// <summary>The map of punches by site, with the verdict and the exception state; no position (slice S1.64c, FR-HRM-ATT-67 to -72, WSP-30; R-973).</summary>
    public const string MapRead = "hrm.location_map.read";

    /// <summary>
    /// Punch positions (gridded or exact) and the evidence of one punch (slice S1.64c, FR-HRM-ATT-72, ROL-03; R-973): only HR Admin in the baseline; first the acceptable-use
    /// acknowledgement; every use access-logged with its scope and purpose.
    /// </summary>
    public const string EvidenceRead = "hrm.location_evidence.read";

    /// <summary>The company-wide count per site while <c>hrm.att.map_executive_enabled</c> is on (MD-17); no baseline role.</summary>
    public const string MapExecutive = "hrm.location_map.executive";

    public const string PurposesRead = "hrm.location_purposes.read";
    public const string PurposesManage = "hrm.location_purposes.manage";

    /// <summary>
    /// The journeys of stops of assigned people (slice S1.81a, CR-199 Part A, R-1920): time, verdict, site and task, never a position; positions need <see cref="EvidenceRead"/> too.
    /// </summary>
    public const string JourneysRead = "hrm.field_journeys.read";

    /// <summary>Who has a field journey (slice S1.81a, R-1917, R-1918): making, changing and ending assignments, and approving another person's; only HR Admin in the baseline.</summary>
    public const string JourneysManage = "hrm.field_journeys.manage";

    /// <summary>The hand-written codes of the HR permission manifest.</summary>
    public static IReadOnlyList<string> HandWritten { get; } =
        [NoticesManage, IndicatorsRead, ExceptionsDecide, MapRead, EvidenceRead, MapExecutive, PurposesManage, JourneysRead, JourneysManage];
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

    /// <summary>The held change of a field journey assignment that needs a second person (slice S1.81a, R-1918).</summary>
    public const string JourneyAssignKind = "hrm.field_journey.assign";

    /// <summary>The job that writes down, when a day begins, who has a field journey on it, and tells people when theirs starts, changes or ends (R-1993, R-1998).</summary>
    public const string JourneyDaysJob = "hrm.field_journey_days";

    /// <summary>Notices to the covered person: their field journeys start, go on under another version, or end. Never a position (R-1998).</summary>
    public const string JourneyStarted = "hrm.field_journey.started";
    public const string JourneyChanged = "hrm.field_journey.changed";
    public const string JourneyEnded = "hrm.field_journey.ended";

    public const string ExceptionRaised = "hrm.location.exception_raised";
    public const string ExceptionDecided = "hrm.location.exception_decided";
    public const string NoticePublished = "hrm.location.notice_published";
    public const string AggregateType = "hrm.attendance_exceptions";
}
