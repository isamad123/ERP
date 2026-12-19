using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Learning;

/// <summary>A rule of mandatory training as sent by HR (slice S1.50b, FR-HRM-LND-04). A change names the row version it was read at.</summary>
public sealed record TrainingRuleInput(Guid? CompanyId, Guid? CourseId, JsonElement? AppliesRule, int? DueWithinDays, int? RecurrenceMonths, DateOnly? StartsOn, long? RowVersion);

/// <summary>Why a person's required training is waived.</summary>
public sealed record TrainingWaiveInput(string? Reason);

/// <summary>
/// Mandatory training, certifications and learning reports (slice S1.50b Build items 5, 6 and 8; FR-HRM-LND-04, LND-05, GHR-09, FR-XM-32). Rules by role, location,
/// grade, unit or any attribute of the S1.23 rule language make a required-training item per person with a due date; the daily job keeps them up to date and
/// reminds; certifications are the learning records that carry an expiry date; the reports are read inside the caller's data scope.
/// </summary>
public interface ITrainingService
{
    Task<PeopleResult> RulesAsync(Guid? courseId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> CreateRuleAsync(TrainingRuleInput input, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateRuleAsync(Guid ruleId, TrainingRuleInput input, CancellationToken cancellationToken);

    Task<PeopleResult> DeactivateRuleAsync(Guid ruleId, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> ApplyRuleAsync(Guid ruleId, CancellationToken cancellationToken);

    Task<PeopleResult> RequirementsAsync(string? status, Guid? unitId, Guid? courseId, Guid? ruleId, Guid? employmentId, int? limit, CancellationToken cancellationToken);

    Task<PeopleResult> MyRequirementsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> WaiveAsync(Guid requirementId, TrainingWaiveInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CertificationsAsync(string? state, Guid? unitId, Guid? employmentId, int? limit, CancellationToken cancellationToken);

    Task<PeopleResult> MyCertificationsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> HoursAndCostReportAsync(DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken);

    /// <summary>Training budget against actual cost by unit, course and month for one year (S1.73d, FR-HRM-LND-09).</summary>
    Task<PeopleResult> BudgetActualReportAsync(int? year, Guid? unitId, CancellationToken cancellationToken);

    Task<PeopleResult> ComplianceReportAsync(CancellationToken cancellationToken);

    Task<PeopleResult> ExpiringReportAsync(int? withinDays, Guid? unitId, CancellationToken cancellationToken);
}
