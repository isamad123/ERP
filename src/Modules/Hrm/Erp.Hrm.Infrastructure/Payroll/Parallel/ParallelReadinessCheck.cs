using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// <c>parallel_run_reviewed</c> (slice S1.62a Build item 5, finding 7, R-655; FR-HRM-PAY-35): an optional item of the readiness checklist. Not configured while the company's setting
/// <c>hrm.parallel.required_cycles</c> is unset (0); passed when that many different pay runs have a current, signed-off comparison; otherwise failed. It is advice for the go-live decision
/// (the registry marks it optional): it never blocks a payroll run and never counts as passed unless the sign-offs exist.
/// </summary>
internal sealed class ParallelReadinessCheck(HrmDbContext db, ISettings settings) : IPayReadinessCheck
{
    public string Code => ParallelNames.ReadinessItem;

    public async Task<ReadinessOutcome> CheckAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var value = (await settings.GetAsync(HrmSettingKeys.HrmParallelRequiredCycles, new SettingContext(context.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        int? required = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 ? n : null;
        var signed = await db.Set<ParallelRun>().AsNoTracking().Where(r => r.CompanyId == context.CompanyId && r.Status == ParallelStatuses.SignedOff && r.SupersededAt == null)
            .Select(r => r.PayRunId).Distinct().CountAsync(cancellationToken).ConfigureAwait(false);
        return ParallelRules.Readiness(required, signed) switch
        {
            ParallelReadiness.NotConfigured => new ReadinessOutcome(ReadinessStatus.NotConfigured),
            ParallelReadiness.Passed => new ReadinessOutcome(ReadinessStatus.Passed),
            _ => new ReadinessOutcome(ReadinessStatus.Failed),
        };
    }
}
