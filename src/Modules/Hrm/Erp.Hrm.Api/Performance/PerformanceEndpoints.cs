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
/// The performance endpoints of slice S1.49a (FR-HRM-PRF-01, PRF-02, GHR-09, FR-XM-32): review cycles (draft, change, open, advance, close), their participants (generated from the
/// eligibility rule, added or left out with a reason), a person's own cycles, goals (make, change, cascade, submit to the line manager, new version, cancel), progress with evidence
/// and its history. The generated reads (<c>/api/hrm/review-cycles</c>, <c>/api/hrm/review-participants</c>, <c>/api/hrm/goals</c>, <c>/api/hrm/goal-updates</c>) list rows in the caller's data
/// scope; the generated writes of the four tables are closed. Evidence is uploaded to <c>/api/doc/attachments</c> with owner type <c>hrm.goals</c> and the goal as owner id.
/// Answers are as for the person endpoints; a goal that waits for a decision is 202.
/// </summary>
public static class PerformanceEndpoints
{
    private static readonly EntitlementMetadata Performance = new("hrm.performance", "hrm");

    public static IEndpointRouteBuilder MapHrmPerformanceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/performance/cycles", async (string? status, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CyclesAsync(status, ct).ConfigureAwait(false))), "catalog", "hrm.review_cycles", PerformancePermissions.ReadCycles);
        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}", async (Guid id, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CycleAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ReadCycles);
        Tag(app.MapPost("/api/hrm/performance/cycles", async (CycleInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateCycleAsync(body, ct).ConfigureAwait(false))), "create", "hrm.review_cycles", PerformancePermissions.ManageCycles);
        Tag(app.MapPut("/api/hrm/performance/cycles/{id:guid}", async (Guid id, CycleInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateCycleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageCycles);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/open", async (Guid id, PerformanceRowVersion? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenCycleAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageCycles);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/advance", async (Guid id, PerformanceRowVersion? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AdvanceCycleAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageCycles);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/close", async (Guid id, PerformanceRowVersion? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseCycleAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageCycles);

        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/participants", async (Guid id, string? status, int? limit, int? offset, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ParticipantsAsync(id, status, limit, offset, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ReadParticipants);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/participants/generate", async (Guid id, GenerateInput? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GenerateParticipantsAsync(id, body ?? new GenerateInput(false), ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageParticipants);
        Tag(app.MapPost("/api/hrm/performance/cycles/{id:guid}/participants", async (Guid id, ParticipantAddInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AddParticipantAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ManageParticipants);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/exclude", async (Guid id, ParticipantReasonInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExcludeParticipantAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", PerformancePermissions.ManageParticipants);
        Tag(app.MapPost("/api/hrm/performance/participants/{id:guid}/include", async (Guid id, ParticipantReasonInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IncludeParticipantAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.review_participants", PerformancePermissions.ManageParticipants);

        Tag(app.MapGet("/api/hrm/performance/my", async (IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyAsync(ct).ConfigureAwait(false))), "catalog", "hrm.goals", PerformancePermissions.ReadGoals);
        Tag(app.MapGet("/api/hrm/performance/goals", async (Guid? cycleId, Guid? employmentId, Guid? orgUnitId, string? view, int? limit, int? offset, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GoalsAsync(cycleId, employmentId, orgUnitId, view, limit, offset, ct).ConfigureAwait(false))), "catalog", "hrm.goals", PerformancePermissions.ReadGoals);
        Tag(app.MapGet("/api/hrm/performance/goals/{id:guid}", async (Guid id, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GoalAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ReadGoals);
        Tag(app.MapGet("/api/hrm/performance/cycles/{id:guid}/goal-tree", async (Guid id, Guid? rootGoalId, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.TreeAsync(id, rootGoalId, ct).ConfigureAwait(false))), "record_action", "hrm.review_cycles", PerformancePermissions.ReadGoals);
        Tag(app.MapPost("/api/hrm/performance/goals", async (GoalInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateGoalAsync(body, ct).ConfigureAwait(false))), "create", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPut("/api/hrm/performance/goals/{id:guid}", async (Guid id, GoalInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateGoalAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPost("/api/hrm/performance/goals/{id:guid}/cascade", async (Guid id, CascadeInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CascadeAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPost("/api/hrm/performance/goals/{id:guid}/submit", async (Guid id, PerformanceRowVersion? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitGoalAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPost("/api/hrm/performance/goals/{id:guid}/versions", async (Guid id, GoalInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewVersionAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPost("/api/hrm/performance/goals/{id:guid}/cancel", async (Guid id, PerformanceRowVersion? body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelGoalAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ManageGoals);
        Tag(app.MapPost("/api/hrm/performance/goals/{id:guid}/progress", async (Guid id, ProgressInput body, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecordProgressAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.RecordProgress);
        Tag(app.MapGet("/api/hrm/performance/goals/{id:guid}/progress", async (Guid id, IPerformanceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ProgressHistoryAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.goals", PerformancePermissions.ReadGoals);
        app.MapHrmReviewEndpoints();
        app.MapHrmTalentEndpoints(); // S1.73c, S1.73d
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.performance").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Performance);
}
