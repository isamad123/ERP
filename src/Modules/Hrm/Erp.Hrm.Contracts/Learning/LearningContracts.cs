namespace Erp.Hrm.Contracts.Learning;

/// <summary>
/// Permissions of learning (slice S1.50a, CR-105; FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32). Courses stay generated master data (<c>hrm.courses.*</c>);
/// the generated writes of sessions, enrolments and learning records are closed: the learning service writes them and the workflow decides enrolments.
/// Reads are the generated <c>&lt;table&gt;.read</c> codes (rows inside the data scope of the grant). Who may be enrolled or recorded for is the data scope.
/// </summary>
public static class LearningPermissions
{
    /// <summary>Schedule, open, change, cancel sessions and record the results of a session (HR and trainers).</summary>
    public const string Manage = "hrm.course_sessions.manage";

    /// <summary>Ask to be enrolled, nominate someone inside the data scope, and withdraw an enrolment.</summary>
    public const string Request = "hrm.session_enrollments.request";

    /// <summary>Enter external learning and correct a learning record (inside the data scope).</summary>
    public const string Record = "hrm.learning_records.record";

    public const string ReadCourses = "hrm.courses.read";

    public const string ReadSessions = "hrm.course_sessions.read";

    public const string ReadEnrolments = "hrm.session_enrollments.read";

    public const string ReadRecords = "hrm.learning_records.read";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Manage, Request, Record];
}

/// <summary>Events, owner types and document types of learning (slice S1.50a).</summary>
public static class LearningEvents
{
    /// <summary>Approval route of an enrolment request.</summary>
    public const string DocumentType = "hrm.enrolment";

    public const string AggregateType = "hrm.course_session";

    /// <summary>Owner type of the files of a person's learning (certificates, proofs): the owner id is the employment (<c>IAttachmentOwner</c>, CR-114).</summary>
    public const string OwnerType = "hrm.learning_uploads";

    /// <summary>The seat was confirmed (approved with a seat free).</summary>
    public const string EnrolmentConfirmed = "hrm.training.enrolment_confirmed";

    /// <summary>A seat came free and the first person on the waitlist got it.</summary>
    public const string WaitlistPromoted = "hrm.training.waitlist_promoted";

    /// <summary>One event per person enrolled, waiting or on the waitlist when a session is cancelled.</summary>
    public const string SessionCancelled = "hrm.training.session_cancelled";
}

/// <summary>The status values of <c>hrm.session_enrollments</c> and <c>hrm.course_sessions</c> that the learning service uses.</summary>
public static class LearningStatus
{
    public const string Planned = "planned";
    public const string Open = "open";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";

    /// <summary>Asked for and waiting for the approval route (self-enrolment or nomination).</summary>
    public const string Requested = "nominated";
    public const string Enrolled = "enrolled";
    public const string Waitlisted = "waitlisted";
    public const string Withdrawn = "withdrawn";
    public const string Attended = "attended";
    public const string NoShow = "no_show";
    public const string Done = "completed";
    public const string Failed = "failed";
}
