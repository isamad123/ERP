using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Performance;

/// <summary>Calibration inputs (S1.73c, FR-HRM-PRF-05). The cycle's guideline and 9-box rules are the customer's entries.</summary>
public sealed record CalibrationProposeInput(Guid? ParticipantId, string? NewRating, string? Reason);

/// <summary>The guideline entered on a cycle: <c>{enforce, ratings:[{rating, maxPercent}]}</c>; null removes it.</summary>
public sealed record GuidelineInput(JsonElement? Guideline, long? RowVersion);

/// <summary>The 9-box rules entered on a cycle: <c>{performanceBands:[{code, minScore}], potentialBands:[code]}</c>; null removes them.</summary>
public sealed record GridRulesInput(JsonElement? Rules, long? RowVersion);

/// <summary>A person's place in the grid by hand: the potential band and, optionally, a performance band that replaces the one worked out (with a reason).</summary>
public sealed record GridPlacementInput(string? PotentialBand, string? PerformanceBand, string? Reason);

/// <summary>A piece of feedback, recognition or check-in note to give (S1.73c, FR-HRM-PRF-07).</summary>
public sealed record FeedbackInput(Guid? ToEmploymentId, string? Kind, string? Body, string? Visibility);

/// <summary>A one-on-one to plan: the team member, the day and the first agenda items.</summary>
public sealed record CheckInInput(Guid? EmployeeEmploymentId, DateOnly? MeetingDate, IReadOnlyList<string>? Agenda);

/// <summary>A change of a one-on-one: agenda items to add (either party), the notes and the status (the manager).</summary>
public sealed record CheckInChangeInput(IReadOnlyList<string>? AddAgenda, string? Notes, string? Status);

/// <summary>An improvement plan to draft (S1.73c, FR-HRM-PRF-08).</summary>
public sealed record ImprovementPlanInput(Guid? EmploymentId, Guid? OwnerEmploymentId, string? Reason, DateOnly? StartDate, DateOnly? EndDate);

/// <summary>An objective, milestone or review date of a plan; the result of one (met, missed) with a note.</summary>
public sealed record PlanItemInput(string? Kind, string? Title, DateOnly? DueDate);

/// <summary>The result of a plan item.</summary>
public sealed record PlanItemResultInput(string? Status, string? Note);

/// <summary>The outcome of a plan: successful, extended (with a new end date) or unsuccessful.</summary>
public sealed record PlanOutcomeInput(string? Outcome, string? Note, DateOnly? NewEndDate);

/// <summary>
/// Calibration, talent grid, continuous feedback, check-ins and improvement plans (slice S1.73c; FR-HRM-PRF-05 to PRF-08, FR-XM-32). A review's own rating is never changed: a calibration is a new row that
/// waits for approval (document type hrm.calibration), the effective rating is the latest approved one. Answers are as the performance service's.
/// </summary>
public interface ITalentService
{
    Task<PeopleResult> CalibrationAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> ProposeAdjustmentAsync(Guid cycleId, CalibrationProposeInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SetGuidelineAsync(Guid cycleId, GuidelineInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SetGridRulesAsync(Guid cycleId, GridRulesInput input, CancellationToken cancellationToken);

    Task<PeopleResult> GridAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> PlaceAsync(Guid cycleId, Guid employmentId, GridPlacementInput input, CancellationToken cancellationToken);

    Task<PeopleResult> GiveFeedbackAsync(FeedbackInput input, CancellationToken cancellationToken);

    Task<PeopleResult> MyFeedbackAsync(string? direction, CancellationToken cancellationToken);

    Task<PeopleResult> FeedbackOfAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> PlanCheckInAsync(CheckInInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeCheckInAsync(Guid id, CheckInChangeInput input, CancellationToken cancellationToken);

    Task<PeopleResult> MyCheckInsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> DraftPlanAsync(ImprovementPlanInput input, CancellationToken cancellationToken);

    Task<PeopleResult> AddPlanItemAsync(Guid planId, PlanItemInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ActivatePlanAsync(Guid planId, CancellationToken cancellationToken);

    Task<PeopleResult> ResultOfItemAsync(Guid itemId, PlanItemResultInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ClosePlanAsync(Guid planId, PlanOutcomeInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelPlanAsync(Guid planId, CancellationToken cancellationToken);

    Task<PeopleResult> PlansAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> MyPlansAsync(CancellationToken cancellationToken);
}

/// <summary>A headcount plan to draft: the unit, period, scenario and the customer's own assumptions.</summary>
public sealed record HeadcountPlanInput(Guid? OrgUnitId, string? Name, string? Scenario, DateOnly? PeriodStart, DateOnly? PeriodEnd, decimal? GrowthPercent, string? BudgetAmount, string? CurrencyCode, string? Assumptions);

/// <summary>One line of a plan; the lines of a draft are replaced as a set.</summary>
public sealed record HeadcountLineInput(Guid? PositionId, Guid? GradeId, int? PlannedHeadcount, string? LineBudget, Guid? RequisitionId, string? Note);

/// <summary>A successor to name: the critical role, the person, the readiness code and the review date.</summary>
public sealed record SuccessorInput(Guid? CriticalRoleId, Guid? EmploymentId, string? Readiness, string? Note, DateOnly? ReviewedOn);

/// <summary>Headcount plans and succession (slice S1.73d; FR-HRM-WFP-01, WFP-02, FR-XM-32). No cost value is built in; amounts are the customer's entries (salary class).</summary>
public interface IPlanningService
{
    Task<PeopleResult> PlansAsync(Guid? orgUnitId, CancellationToken cancellationToken);

    Task<PeopleResult> PlanAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> DraftAsync(HeadcountPlanInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ReplaceLinesAsync(Guid id, IReadOnlyList<HeadcountLineInput> lines, CancellationToken cancellationToken);

    Task<PeopleResult> ApproveAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> NameSuccessorAsync(SuccessorInput input, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawSuccessorAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> SuccessionAsync(CancellationToken cancellationToken);
}
