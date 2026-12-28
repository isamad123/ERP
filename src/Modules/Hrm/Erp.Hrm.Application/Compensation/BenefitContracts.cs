using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compensation;

/// <summary>Make or change a benefit plan (slice S1.44a Build item 3, FR-HRM-CMP-05). The premium components are pay components of the company; the eligibility rule is the S1.23 rule language.</summary>
public sealed class BenefitPlanRequest
{
    public Guid? CompanyId { get; init; }

    public string? Code { get; init; }

    public Dictionary<string, string>? Name { get; init; }

    public string? Kind { get; init; }

    public string? Provider { get; init; }

    public JsonElement? EligibilityRule { get; init; }

    public JsonElement? Coverage { get; init; }

    public Guid? EmployeePremiumComponentId { get; init; }

    public Guid? EmployerPremiumComponentId { get; init; }

    public string? CurrencyCode { get; init; }

    public bool? IsActive { get; init; }

    /// <summary>G8 (R-3310): how approved claims are paid, one of <see cref="BenefitClaimPayment.Ways"/>; a new plan without it: outside.</summary>
    public string? ClaimsPaidVia { get; init; }

    /// <summary>G8: the pay component that carries a claim the company pays.</summary>
    public Guid? ClaimComponentId { get; init; }

    /// <summary>The version a change was made from; another one is refused (409), so nobody overwrites somebody else's change unseen.</summary>
    public long? RowVersion { get; init; }
}

/// <summary>Enrol an employee in a plan from a date, with the dependants covered (from the family records) and the premiums per pay period.</summary>
public sealed class BenefitEnrollmentRequest
{
    public Guid? PlanId { get; init; }

    public Guid? EmploymentId { get; init; }

    public DateOnly? ValidFrom { get; init; }

    public string? CoverageLevel { get; init; }

    public List<Guid>? CoveredRelationIds { get; init; }

    public decimal? EmployeePremium { get; init; }

    public decimal? EmployerPremium { get; init; }

    public string? PolicyNumber { get; init; }
}

/// <summary>End an enrolment on a date (the date itself is no longer covered).</summary>
public sealed class BenefitEnrollmentEnd
{
    public DateOnly? ValidTo { get; init; }
}

/// <summary>A claim against an enrolment. The patient is the employee (no relation) or one of the covered dependants.</summary>
public sealed class BenefitClaimRequest
{
    public Guid? EnrollmentId { get; init; }

    public DateOnly? ClaimDate { get; init; }

    public Guid? PatientRelationId { get; init; }

    public decimal? AmountClaimed { get; init; }
}

/// <summary>The decision on a claim: <c>approve</c> with the amount approved, or <c>reject</c>.</summary>
public sealed class BenefitClaimDecision
{
    public string? Decision { get; init; }

    public decimal? AmountApproved { get; init; }

    /// <summary>Why: required for a refusal and for less than claimed (G8). The person reads it.</summary>
    public string? Reason { get; init; }

    public const int MaxReason = 1000;
}

public interface IBenefitService
{
    Task<PeopleResult> PlansAsync(Guid companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreatePlanAsync(BenefitPlanRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdatePlanAsync(Guid id, BenefitPlanRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> EnrollmentsAsync(Guid companyId, Guid? employmentId, Guid? planId, DateOnly? asOf, CancellationToken cancellationToken);

    Task<PeopleResult> EnrollAsync(BenefitEnrollmentRequest request, CancellationToken cancellationToken);

    /// <summary>A change from a date: the enrolment in force ends on that date and a new row starts on it, in one transaction.</summary>
    Task<PeopleResult> ChangeEnrollmentAsync(Guid id, BenefitEnrollmentRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> EndEnrollmentAsync(Guid id, BenefitEnrollmentEnd request, CancellationToken cancellationToken);

    Task<PeopleResult> ClaimsAsync(Guid companyId, Guid? employmentId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitClaimAsync(BenefitClaimRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> DecideClaimAsync(Guid id, BenefitClaimDecision request, CancellationToken cancellationToken);

    Task<PeopleResult> MarkClaimPaidAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The caller's own enrolments and claims (never another person's).</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);
}

/// <summary>The allowances and perquisites report (CMP-03): filters.</summary>
public sealed class AllowanceReportQuery
{
    public Guid? CompanyId { get; init; }

    public DateOnly? AsOf { get; init; }

    public Guid? ComponentId { get; init; }

    public string? Kind { get; init; }

    public string? Search { get; init; }
}

public interface IAllowanceReportService
{
    Task<PeopleResult> ReportAsync(AllowanceReportQuery query, CancellationToken cancellationToken);

    /// <summary>Rows for the export engine, in the caller's own scope; null when the caller has no right to the report.</summary>
    Task<IReadOnlyList<System.Text.Json.Nodes.JsonObject>?> RowsAsync(AllowanceReportQuery query, CancellationToken cancellationToken);
}
