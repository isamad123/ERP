using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Learning;

/// <summary>A session as sent by HR or a trainer (slice S1.50a, FR-HRM-LND-02). A change names the row version it was read at.</summary>
public sealed record SessionInput(Guid? CourseId, DateTimeOffset? StartAt, DateTimeOffset? EndAt, string? Venue, Guid? LocationId, string? Trainer, int? Capacity, long? RowVersion);

/// <summary>Why a session is cancelled (the enrolled are told).</summary>
public sealed record SessionCancelInput(string? Reason, long? RowVersion);

/// <summary>A request to be enrolled in a session: for the caller's own employment unless another is named (the data scope of the grant decides who may be nominated).</summary>
public sealed record EnrolmentRequestInput(Guid? SessionId, Guid? EmploymentId);

/// <summary>What happened to one participant of a session (outcome: passed, failed, completed, attended or no_show).</summary>
public sealed record ParticipantResultInput(
    Guid? EnrolmentId, string? Outcome, decimal? AttendancePct, decimal? Score, string? Result, DateOnly? ExpiresOn, Guid? CertificateFileId, JsonElement? Feedback);

/// <summary>The results of a session's roster, recorded once the session has taken place.</summary>
public sealed record SessionResultsInput(IReadOnlyList<ParticipantResultInput>? Results, long? RowVersion);

/// <summary>What a participant thought of a session (G34, B164; FR-HRM-LND-03): a rating of 1 to 5 and, if they like, a text.</summary>
public sealed record SessionFeedbackInput(int? Rating, string? Comment);

/// <summary>Learning completed outside the company's sessions (external courses, online courses), entered by HR or a manager.</summary>
public sealed record ExternalRecordInput(
    Guid? EmploymentId, Guid? CourseId, string? Title, DateOnly? CompletedOn, decimal? Hours, string? Outcome, decimal? Score, string? Result, Guid? CertificateFileId, DateOnly? ExpiresOn);

/// <summary>A correction of a learning record: the whole corrected record, kept as a new row that names the one it replaces.</summary>
public sealed record RecordCorrectionInput(
    string? Title, DateOnly? CompletedOn, decimal? Hours, string? Outcome, decimal? Score, decimal? AttendancePct, string? Result, Guid? CertificateFileId, DateOnly? ExpiresOn);

/// <summary>
/// The learning service (slice S1.50a Build items 1 to 4; FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32): the catalogue with sessions and free seats, sessions,
/// enrolment with prerequisites, the unit's budget and the approval route, the waitlist, the roster and the learning record.
/// </summary>
public interface ILearningService
{
    Task<PeopleResult> CatalogueAsync(string? search, CancellationToken cancellationToken);

    Task<PeopleResult> SessionsAsync(Guid? courseId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> SessionAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateSessionAsync(SessionInput input, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateSessionAsync(Guid sessionId, SessionInput input, CancellationToken cancellationToken);

    Task<PeopleResult> OpenSessionAsync(Guid sessionId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> CancelSessionAsync(Guid sessionId, SessionCancelInput input, CancellationToken cancellationToken);

    Task<PeopleResult> RecordResultsAsync(Guid sessionId, SessionResultsInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CheckEnrolmentAsync(Guid sessionId, Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestEnrolmentAsync(EnrolmentRequestInput input, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawEnrolmentAsync(Guid enrolmentId, CancellationToken cancellationToken);

    /// <summary>The caller's own feedback on a session they had a seat in, once it is over; sent again it replaces the earlier one.</summary>
    Task<PeopleResult> GiveFeedbackAsync(Guid enrolmentId, SessionFeedbackInput input, CancellationToken cancellationToken);

    Task<PeopleResult> MyLearningAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> TeamAsync(int? limit, CancellationToken cancellationToken);

    Task<PeopleResult> AddExternalRecordAsync(ExternalRecordInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CorrectRecordAsync(Guid recordId, RecordCorrectionInput input, CancellationToken cancellationToken);
}
