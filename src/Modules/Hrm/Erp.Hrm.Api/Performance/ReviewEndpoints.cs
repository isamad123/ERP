using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Performance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Performance;

/// <summary>
/// The review endpoints of slice S1.49b (FR-HRM-PRF-04, PRF-09, GHR-02, FR-XM-32, CR-113): who reviews whom (generated for self, manager and skip-level; proposed, approved or assigned for peers), a rater's own inbox
/// and form, results with the anonymity rule, sign-off and acknowledgement, and the outcome suggestions. The generated endpoints of <c>hrm.review_assignments</c> and <c>hrm.form_responses</c> are closed: no answer
/// of these routes names who rated in a peer or 360 review. Answers are as for the performance endpoints; a sign-off that waits for HR is 202.
/// </summary>
public static class ReviewEndpoints
{
    private static readonly EntitlementMetadata Performance = new("hrm.performance", "hrm");

    public static IEndpointRouteBuilder MapHrmReviewEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/reviews", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OverviewAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", PerformancePermissions.ReadParticipants);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/assignments/generate", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateAssignmentsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.ManageAssignments);
        Tag(app.MapGet("/api/hrm/performance/participants/{id:guid}/reviews", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ParticipantReviewsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", PerformancePermissions.ReadParticipants);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/assignments", async (Guid id, ReviewAssignInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AssignAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.ManageAssignments);
        Tag(app.MapPost("/api/hrm/performance/assignments/{id:guid}/decide", async (Guid id, ReviewDecideInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.ManageAssignments);
        Tag(app.MapPost("/api/hrm/performance/assignments/{id:guid}/cancel", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAssignmentAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.ManageAssignments);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/assignments/stop", async (Guid id, ReviewStopInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.StopAskingAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.ManageAssignments);

        Tag(app.MapGet("/api/hrm/performance/my-reviews", async (IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.InboxAsync(ct).ConfigureAwait(false))), "catalog", "hrm.review_assignments", ReviewPermissions.Respond);
        Tag(app.MapGet("/api/hrm/performance/assignments/{id:guid}/form", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.FormAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.Respond);
        Tag(app.MapPut("/api/hrm/performance/assignments/{id:guid}/answers", async (Guid id, ReviewAnswersInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SaveAnswersAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.Respond);
        Tag(app.MapPost("/api/hrm/performance/assignments/{id:guid}/submit", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.Respond);
        Tag(app.MapPost("/api/hrm/performance/assignments/{id:guid}/decline", async (Guid id, ReviewDeclineInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeclineAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_assignments", ReviewPermissions.Respond);

        Tag(app.MapGet("/api/hrm/performance/participants/{id:guid}/results", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ResultsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", PerformancePermissions.ReadParticipants);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/signoff-request", async (Guid id, PerformanceRowVersion? body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequestSignoffAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", ReviewPermissions.RequestSignoff);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/acknowledge", async (Guid id, ReviewAcknowledgeInput? body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AcknowledgeAsync(id, body ?? new ReviewAcknowledgeInput(null), ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", ReviewPermissions.Acknowledge);

        Tag(app.MapPut("/api/hrm/performance/cycles/{id:guid}/outcome-rules", async (Guid id, OutcomeRulesInput body, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SetOutcomeRulesAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageCycles);
        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/outcomes", async (Guid id, IReviewService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OutcomesAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", ReviewPermissions.ReadOutcomes);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.performance").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Performance);
}
