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

/// <summary>What the contribution preview is asked (slice S1.37 Build item 10): the run, the named versions (contribution_scheme policy versions and statutory table versions) and optionally the employees.</summary>
public sealed record ContributionPreviewInput(Guid? RunId, IReadOnlyList<Guid>? VersionIds, IReadOnlyList<Guid>? EmploymentIds);

/// <summary>The impact preview of new contribution versions over a run's stored snapshots (slice S1.37 Build item 10; GHR-08). Writes nothing.</summary>
public interface IContributionPreviewService
{
    /// <summary><c>POST /api/hrm/pay/contributions/preview</c>: old and new amounts per contribution component and employee, and the totals.</summary>
    Task<PeopleResult> PreviewAsync(ContributionPreviewInput input, CancellationToken cancellationToken);
}

/// <summary>The problem keys of the contribution preview (kept in step with the localization files by a unit test).</summary>
public static class ContributionPreviewKeys
{
    public const string RunNotCalculated = "errors.hrm.pay.contribution.preview_run_not_calculated";
    public const string VersionUnknown = "errors.hrm.pay.contribution.preview_version_unknown";
    public const string TooMany = "errors.hrm.pay.contribution.preview_too_many";

    public static IReadOnlyList<string> All { get; } = [RunNotCalculated, VersionUnknown, TooMany];
}
