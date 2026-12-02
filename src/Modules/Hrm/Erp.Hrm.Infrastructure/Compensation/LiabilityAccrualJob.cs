using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// The job <c>hrm.liability_accrue</c> (slice S1.44b Build item 6; FR-HRM-CMP-07, CR-100 S1.44b detail): daily, it accrues the liabilities of every pay period that has a locked regular run and no accrual yet. A period
/// is accrued once by the job; HR recalculates a period on demand through the endpoint (the correction is a reversal and a new row). The job checks no permission and declares none (R-009); the change log
/// names the job actor. The calculators decide what a liability is: without one the kind is reported, never accrued as zero (Q3).
/// </summary>
internal sealed class LiabilityAccrualJob : IJobHandler
{
    public string Code => FundEvents.AccrualJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var periods = await job.Services.GetRequiredService<ILiabilityService>().AccrueDuePeriodsAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", "liability accrual: " + periods + " period(s) accrued", cancellationToken).ConfigureAwait(false);
    }
}
