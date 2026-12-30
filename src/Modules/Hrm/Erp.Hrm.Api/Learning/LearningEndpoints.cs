using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Learning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Erp.BuildingBlocks.Contracts.Api;

namespace Erp.Hrm.Api.Learning;

/// <summary>
/// The learning endpoints of slice S1.50a (FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32): the catalogue with upcoming sessions and free seats, sessions (schedule,
/// open, change, cancel, results), the enrolment check and request (decided by the approval route <c>hrm.enrolment</c>, through the shared <c>/api/wf</c>
/// endpoints), withdrawal, a person's learning, the team's learning, and the learning record (external entries and corrections). The generated reads
/// (<c>/api/hrm/courses</c>, <c>/api/hrm/course-sessions</c>, <c>/api/hrm/session-enrollments</c>, <c>/api/hrm/learning-records</c>) list rows in the caller's data
/// scope; the generated writes of sessions, enrolments and records are closed, courses stay generated master data. Certificates are uploaded to
/// <c>/api/doc/attachments</c> with owner type <c>hrm.learning_uploads</c> and the employment as owner id. Answers are as for the person endpoints;
/// an enrolment that waits for a decision is 202.
/// </summary>
public static class LearningEndpoints
{
    private static readonly EntitlementMetadata Learning = new("hrm.learning", "hrm");

    public static IEndpointRouteBuilder MapHrmLearningEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/learning/catalogue", async (string? search, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CatalogueAsync(search, ct).ConfigureAwait(false))), "catalog", "hrm.courses", LearningPermissions.ReadCourses);
        Tag(app.MapGet("/api/hrm/learning/sessions", async (Guid? courseId, string? status, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SessionsAsync(courseId, status, ct).ConfigureAwait(false))), "catalog", "hrm.course_sessions", LearningPermissions.ReadSessions);
        Tag(app.MapGet("/api/hrm/learning/sessions/{id:guid}", async (Guid id, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SessionAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.ReadSessions);
        Tag(app.MapPost("/api/hrm/learning/sessions", async (SessionInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateSessionAsync(body, ct).ConfigureAwait(false))), "create", "hrm.course_sessions", LearningPermissions.Manage);
        Tag(app.MapPut("/api/hrm/learning/sessions/{id:guid}", async (Guid id, SessionInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateSessionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.Manage);
        Tag(app.MapPost("/api/hrm/learning/sessions/{id:guid}/open", async (Guid id, LearningRowVersion? body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenSessionAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.Manage);
        Tag(app.MapPost("/api/hrm/learning/sessions/{id:guid}/cancel", async (Guid id, SessionCancelInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelSessionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.Manage);
        Tag(app.MapPost("/api/hrm/learning/sessions/{id:guid}/results", async (Guid id, SessionResultsInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecordResultsAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.Manage);
        Tag(app.MapGet("/api/hrm/learning/sessions/{id:guid}/enrolment-check", async (Guid id, Guid? employmentId, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CheckEnrolmentAsync(id, employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.course_sessions", LearningPermissions.Request);
        Tag(app.MapPost("/api/hrm/learning/enrolments", async (EnrolmentRequestInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestEnrolmentAsync(body, ct).ConfigureAwait(false))), "create", "hrm.session_enrollments", LearningPermissions.Request);
        Tag(app.MapPost("/api/hrm/learning/enrolments/{id:guid}/feedback", async (Guid id, SessionFeedbackInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GiveFeedbackAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.session_enrollments", LearningPermissions.ReadEnrolments);
        Tag(app.MapPost("/api/hrm/learning/enrolments/{id:guid}/withdraw", async (Guid id, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WithdrawEnrolmentAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.session_enrollments", LearningPermissions.Request);
        Tag(app.MapGet("/api/hrm/learning/my", async (Guid? employmentId, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyLearningAsync(employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.learning_records", LearningPermissions.ReadRecords);
        Tag(app.MapGet("/api/hrm/learning/team", async (int? limit, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TeamAsync(limit, ct).ConfigureAwait(false))), "catalog", "hrm.session_enrollments", LearningPermissions.ReadEnrolments);
        Tag(app.MapPost("/api/hrm/learning/records", async (ExternalRecordInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddExternalRecordAsync(body, ct).ConfigureAwait(false))), "create", "hrm.learning_records", LearningPermissions.Record);
        Tag(app.MapPost("/api/hrm/learning/records/{id:guid}/correct", async (Guid id, RecordCorrectionInput body, ILearningService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CorrectRecordAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.learning_records", LearningPermissions.Record);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.learning").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Learning);
}

/// <summary>The row version an action was made against (optional: without it the latest is used).</summary>
public sealed record LearningRowVersion(long? RowVersion);
