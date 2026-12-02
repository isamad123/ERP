using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>
/// Pending retroactive adjustments into the next open regular run (slice S1.39a Build item 2, FR-HRM-PAY-16, FR-XM-26; ruling Q2): every pending adjustment of an
/// employee whose original period ended before the run's period starts becomes an arrears item of its component, dated by the first day of its original period
/// (<see cref="PayInputItem.PeriodStart"/>), so the engine pays one line per component and period (<c>pay_result_lines.period_start</c>) and the tax calculator treats it
/// as arrears (S1.36b). Reading changes nothing: the adjustment is marked applied when the run locks (<see cref="RetroLocking"/>), so a recalculation, an exclusion or a
/// cancelled run never has to give it back. Only regular runs take them (off-cycle runs are S1.39b, the final settlement S1.43, ruling Q7).
/// </summary>
internal sealed class RetroInputProvider(HrmDbContext db) : IPayInputProvider
{
    public string Code => RetroCodes.Provider;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == request.PayRunId).Select(r => new { r.Kind, r.CurrencyCode }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (run?.Kind != "regular")
        {
            return [];
        }

        var ids = request.EmploymentIds.ToList();
        var rows = await (from a in db.Set<RetroAdjustment>().AsNoTracking()
                          join p in db.Set<PayPeriod>().AsNoTracking() on a.OriginalPayPeriodId equals p.Id
                          // An adjustment in another currency than the run's waits (review S1.39a finding 8): an amount is never paid as another currency.
                          where ids.Contains(a.EmploymentId) && a.CompanyId == request.CompanyId && a.Status == "pending" && p.EndDate < request.PeriodStart && a.CurrencyCode == run.CurrencyCode
                          orderby a.EmploymentId, p.StartDate, a.ComponentId, a.Id
                          select new { a.Id, a.EmploymentId, a.ComponentId, a.Amount, p.StartDate })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new PayInputItem(r.EmploymentId, RetroCodes.Provider, RetroCodes.Source, r.Id, ComponentId: r.ComponentId, Amount: r.Amount, PeriodStart: r.StartDate))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;
}
