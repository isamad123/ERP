using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>The approved rates of a pay period as the engine reads them (slice S1.75b, R-2064, R-2065; FR-HRM-PAY-37). Reads only.</summary>
internal static class PeriodRates
{
    /// <summary>The rate in force of each currency asked for, into the run's currency, in currency order.</summary>
    public static async Task<List<SnapshotRate>> InForceAsync(HrmDbContext db, Guid payPeriodId, string into, IReadOnlyCollection<string> currencies, CancellationToken ct) =>
        [.. (await db.Set<PayPeriodRate>().AsNoTracking()
                .Where(r => r.PayPeriodId == payPeriodId && r.SupersededAt == null && r.ToCurrency == into && currencies.Contains(r.FromCurrency))
                .Select(r => new { r.Id, r.FromCurrency, r.Rate, r.RateDate }).ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(r => r.FromCurrency, StringComparer.Ordinal).Select(r => new SnapshotRate(r.Id, r.FromCurrency, r.Rate, r.RateDate))];

    /// <summary>The rates one employee's compensation rows need, or null when they need none or none was approved (the snapshot then keeps the form it always had).</summary>
    public static IReadOnlyList<SnapshotRate>? Of(IReadOnlyList<SnapshotRate> rates, IEnumerable<CompensationAssignment> compensation)
    {
        var currencies = compensation.Select(c => c.CurrencyCode).ToHashSet(StringComparer.Ordinal);
        List<SnapshotRate> own = [.. rates.Where(r => currencies.Contains(r.FromCurrency))];
        return own.Count == 0 ? null : own;
    }
}
