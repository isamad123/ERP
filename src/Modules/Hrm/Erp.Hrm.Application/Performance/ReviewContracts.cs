using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Performance;

/// <summary>A reviewer put on a person's review: the type (manager, skip_level, peer, 360) and who. A person proposing for themself may only propose peers.</summary>
public sealed record ReviewAssignInput(string? ReviewType, Guid? ReviewerEmploymentId, DateOnly? DueDate);

/// <summary>A decision on a proposed peer: approve or reject (with a reason).</summary>
public sealed record ReviewDecideInput(bool? Approve, string? Reason);

/// <summary>The anonymous kind (peer, 360) of which nobody more is asked.</summary>
public sealed record ReviewStopInput(string? ReviewType);

/// <summary>Answers to save in a review: the block id and its value; the row version of the response when the form was read.</summary>
public sealed record ReviewAnswersInput(JsonElement Answers, long? RowVersion);

/// <summary>Why a reviewer declines.</summary>
public sealed record ReviewDeclineInput(string? Reason);

/// <summary>What the employee writes when acknowledging a signed-off review.</summary>
public sealed record ReviewAcknowledgeInput(string? Comment);

/// <summary>The customer's map from a final score to a suggestion: bands <c>{minScore, maxScore, suggestion}</c> in order, none built in.</summary>
public sealed record OutcomeRulesInput(JsonElement? Rules, long? RowVersion);

/// <summary>
/// The review service (slice S1.49b Build items 5 to 7; FR-HRM-PRF-04, PRF-09, GHR-02, FR-XM-32): who reviews whom, the rater's own form, results with the anonymity rule, sign-off
/// and outcomes. A rater of an anonymous type (peer, 360) is never returned by any read; results of those types come only as aggregates once nobody of that kind is still asked and enough people answered (R-3571).
/// </summary>
public interface IReviewService
{
    Task<PeopleResult> GenerateAssignmentsAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> OverviewAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> ParticipantReviewsAsync(Guid participantId, CancellationToken cancellationToken);

    Task<PeopleResult> AssignAsync(Guid participantId, ReviewAssignInput input, CancellationToken cancellationToken);

    Task<PeopleResult> DecideAsync(Guid assignmentId, ReviewDecideInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAssignmentAsync(Guid assignmentId, CancellationToken cancellationToken);

    Task<PeopleResult> StopAskingAsync(Guid participantId, ReviewStopInput input, CancellationToken cancellationToken);

    Task<PeopleResult> InboxAsync(CancellationToken cancellationToken);

    Task<PeopleResult> FormAsync(Guid assignmentId, CancellationToken cancellationToken);

    Task<PeopleResult> SaveAnswersAsync(Guid assignmentId, ReviewAnswersInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid assignmentId, CancellationToken cancellationToken);

    Task<PeopleResult> DeclineAsync(Guid assignmentId, ReviewDeclineInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ResultsAsync(Guid participantId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestSignoffAsync(Guid participantId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeAsync(Guid participantId, ReviewAcknowledgeInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SetOutcomeRulesAsync(Guid cycleId, OutcomeRulesInput input, CancellationToken cancellationToken);

    Task<PeopleResult> OutcomesAsync(Guid cycleId, CancellationToken cancellationToken);
}
