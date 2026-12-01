using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The contribution summary and the "who may be missing" list (slice S1.37a Build items 2 and 6).</summary>
public interface IContributionService
{
    /// <summary>
    /// Totals of a run per scheme and region, and a page of its employees' shares (<c>GET /api/hrm/pay/contributions</c>): permission <c>hrm.pay.results.read</c>, the run
    /// and its results under the caller's data scope, amounts, bases and rates only with the salary class of each line (GHR-06; totals add the lines shown).
    /// </summary>
    Task<PeopleResult> SummaryAsync(Guid? runId, string? scheme, int? page, int? pageSize, CancellationToken cancellationToken);

    /// <summary>
    /// The employees of a company who may be missing a scheme's registration on a date (<c>GET /api/hrm/pay/contributions/missing</c>; ruling Q2): those the scheme's
    /// eligibility rule suggests, or whose pay structure in force carries a component the scheme pays into, who have no registration row of the scheme on the date
    /// (an exempt row is a decision, not a gap). Permission <c>hrm.employment_statutory_registrations.read</c>, employments under the caller's data scope; no amount.
    /// </summary>
    Task<PeopleResult> MissingAsync(Guid? companyId, string? scheme, Guid? employmentId, DateOnly? asOf, CancellationToken cancellationToken);
}

/// <summary>The gratuity figure for HR (slice S1.37 Build items 7, 9 and 10).</summary>
public interface IGratuityService
{
    /// <summary>
    /// The gratuity a person has earned on a date (default: the company's today), optionally under a named <c>gratuity</c> policy version (the impact preview of a new
    /// version): <c>GET /api/hrm/employments/{id}/gratuity</c>. Permission <c>hrm.pay.gratuity.read</c> (and <c>hrm.policies.read</c> for a named version), the
    /// employment under the caller's data scope, amounts only with the salary class (GHR-06).
    /// </summary>
    Task<PeopleResult> AmountAsync(Guid employmentId, DateOnly? asOf, Guid? policyVersionId, CancellationToken cancellationToken);
}
