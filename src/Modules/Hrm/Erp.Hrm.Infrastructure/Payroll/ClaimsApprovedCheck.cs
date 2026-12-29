using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// The readiness item "claims approved" (slice G6, line B28, R-3287; FR-HRM-PAY-38, FR-HRM-EXP-01): it fails for employees of the pay group whose expense claim, sent on or before the period's last day, still waits for a
/// decision. A claim decided after the run is calculated is paid a month later. A draft is its person's own affair and an approved claim is already an input of payroll, so neither is named.
/// </summary>
internal sealed class ClaimsApprovedCheck(HrmDbContext db, IDataScopeFilter scope, EmploymentApplier applier) : IPayReadinessCheck
{
    public string Code => "claims_approved";

    public async Task<ReadinessOutcome> CheckAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var zone = await applier.ZoneAsync(context.CompanyId, cancellationToken).ConfigureAwait(false);
        var until = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(context.End.AddDays(1).ToDateTime(TimeOnly.MinValue), zone));
        var inGroup = await PayReadinessQueries.InGroupAsync(db, scope, context, cancellationToken).ConfigureAwait(false);
        var waiting = db.Set<ExpenseClaim>().AsNoTracking().Where(c => c.Status == "submitted" && c.SubmittedAt < until).Select(c => c.EmploymentId);
        return await PayReadinessQueries.OutcomeAsync(inGroup.Where(e => waiting.Contains(e.Id)), cancellationToken).ConfigureAwait(false);
    }
}
