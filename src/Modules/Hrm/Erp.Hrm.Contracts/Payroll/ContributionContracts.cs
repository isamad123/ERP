namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// One contribution share a run's result holds (slice S1.37a Build items 4 to 6): the result and its line, the employee, the scheme (its code, purpose
/// <c>statutory</c> or <c>provident_fund</c>, and the share <c>employee</c> or <c>employer</c>), the region the rates were read by (null for a scheme that is not
/// provincial), the component, the base after its ceiling and the rate (the line's <c>units</c> and <c>rate</c>) and the amount. Scheme, share and region are those the
/// calculation used, read from the employee's frozen snapshot (FR-HRM-PAY-31), never worked out again.
/// </summary>
public sealed record ContributionLine(
    Guid PayRunId,
    Guid ResultId,
    Guid ResultLineId,
    Guid EmploymentId,
    string Scheme,
    string Purpose,
    string Share,
    string? Region,
    Guid ComponentId,
    string ComponentCode,
    decimal? Base,
    decimal? Rate,
    decimal Amount);

/// <summary>
/// The contribution shares of a run (slice S1.37a Build items 5 and 6): the query behind <c>GET /api/hrm/pay/contributions</c>, for S1.44b (the provident fund ledger
/// written from the <c>provident_fund</c> lines when a run locks) and S1.46b (contribution lists and returns). It applies no permission, data scope or field security:
/// a caller answering a person checks them itself (the summary endpoint does). Lines of shares with no applicable registration (nothing contributed) are left out.
/// </summary>
public interface IContributionLines
{
    /// <summary>The shares of the run's results, optionally of one scheme, ordered by employment, scheme and share.</summary>
    Task<IReadOnlyList<ContributionLine>> ForRunAsync(Guid payRunId, string? scheme, CancellationToken cancellationToken);
}
