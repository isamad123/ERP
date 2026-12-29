using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Performance;

/// <summary>A cycle as sent by HR (slice S1.49a, FR-HRM-PRF-01). Only a draft takes every field; an open cycle takes new name and deadlines. A change names the row version it was read at.</summary>
public sealed record CycleInput(
    Guid? CompanyId, string? Name, string? CycleType, DateOnly? PeriodStart, DateOnly? PeriodEnd, Guid? FormId, JsonElement? EligibilityRule, JsonElement? Phases,
    IReadOnlyList<string>? ReviewTypes, long? RowVersion);

/// <summary>Participants found by the cycle's eligibility rule; with <c>Preview</c> nothing is written.</summary>
public sealed record GenerateInput(bool? Preview);

/// <summary>A person added to a cycle by HR (the reason is required).</summary>
public sealed record ParticipantAddInput(Guid? EmploymentId, string? Reason);

/// <summary>Why a person is left out of a cycle or put back (the reason is required for leaving out).</summary>
public sealed record ParticipantReasonInput(string? Reason, long? RowVersion);

/// <summary>
/// A goal as sent by its owner, the manager or HR (FR-HRM-PRF-02). A person's goal names the owner (the caller's own employment when nothing is named); a unit goal names the
/// unit; <c>CompanyGoal</c> (HR only) makes a goal of the whole company. A change names the row version it was read at. <c>Target</c> is <c>{value, unit, direction, start?}</c>.
/// </summary>
public sealed record GoalInput(
    Guid? CycleId, Guid? OwnerEmploymentId, Guid? OrgUnitId, bool? CompanyGoal, string? Framework, string? Title, string? Description, decimal? Weight, JsonElement? Target, DateOnly? DueDate,
    string? Perspective, long? RowVersion);

/// <summary>One sub-goal of a cascade: the person or unit it goes to.</summary>
public sealed record CascadeChildInput(Guid? OwnerEmploymentId, Guid? OrgUnitId, string? Title, string? Description, decimal? Weight, JsonElement? Target, DateOnly? DueDate);

/// <summary>A parent goal broken down into sub-goals whose weights add up to the parent's weight, written together.</summary>
public sealed record CascadeInput(IReadOnlyList<CascadeChildInput>? Children);

/// <summary>A progress update: the actual figure (the percentage is computed in decimal from the goal's target), or a percentage when the goal has no numeric target.</summary>
public sealed record ProgressInput(decimal? Progress, JsonElement? Actual, string? Comment, IReadOnlyList<Guid>? FileIds);

/// <summary>The row version an action was made against (optional: without it the latest is used).</summary>
public sealed record PerformanceRowVersion(long? RowVersion);

/// <summary>
/// The performance service (slice S1.49a Build items 1 to 3; FR-HRM-PRF-01, PRF-02, GHR-09, FR-XM-32): review cycles with eligibility rules, phases and participants,
/// goals with cascade, approval, versions and progress.
/// </summary>
public interface IPerformanceService
{
    Task<PeopleResult> CyclesAsync(string? status, CancellationToken cancellationToken);

    Task<PeopleResult> CycleAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateCycleAsync(CycleInput input, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateCycleAsync(Guid cycleId, CycleInput input, CancellationToken cancellationToken);

    Task<PeopleResult> OpenCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> AdvanceCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> CloseCycleAsync(Guid cycleId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> ParticipantsAsync(Guid cycleId, string? status, int? limit, int? offset, CancellationToken cancellationToken);

    Task<PeopleResult> GenerateParticipantsAsync(Guid cycleId, GenerateInput input, CancellationToken cancellationToken);

    Task<PeopleResult> AddParticipantAsync(Guid cycleId, ParticipantAddInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ExcludeParticipantAsync(Guid participantId, ParticipantReasonInput input, CancellationToken cancellationToken);

    Task<PeopleResult> IncludeParticipantAsync(Guid participantId, ParticipantReasonInput input, CancellationToken cancellationToken);

    Task<PeopleResult> MyAsync(CancellationToken cancellationToken);

    Task<PeopleResult> GoalsAsync(Guid? cycleId, Guid? employmentId, Guid? orgUnitId, string? view, int? limit, int? offset, CancellationToken cancellationToken);

    Task<PeopleResult> GoalAsync(Guid goalId, CancellationToken cancellationToken);

    Task<PeopleResult> TreeAsync(Guid cycleId, Guid? rootGoalId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateGoalAsync(GoalInput input, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateGoalAsync(Guid goalId, GoalInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CascadeAsync(Guid goalId, CascadeInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitGoalAsync(Guid goalId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> NewVersionAsync(Guid goalId, GoalInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelGoalAsync(Guid goalId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> RecordProgressAsync(Guid goalId, ProgressInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ProgressHistoryAsync(Guid goalId, CancellationToken cancellationToken);
}
