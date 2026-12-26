using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// The tax year to date at a run's lock (S1.83b, R-2129). A result stores the year to date it was worked out from; two runs of a month that were both worked out before either was locked do not hold each
/// other, so neither would give the payslip and the tax certificate the full figure. The lock therefore reads the year to date again, for the people another run may have changed it for, and sends the run back
/// when it is not the one the results used: a run locked, reopened or worked out again since, or a result reversed since. Nothing is stored for it, and a run worked out again with fresh data holds what is
/// read here, so it locks the next time.
/// </summary>
internal static class YearToDateAtLock
{
    private const int Batch = 250;

    /// <summary>The employees of the run (in <paramref name="rows"/>) whose results were worked out from another tax year to date than the one that stands now.
    /// <paramref name="otherEmploymentEitherWay"/>: the results of the same month of another employment of the person may be counted or not (the tax certificate, where it depends on which of the two was final
    /// first; review of S1.83b, L6). The lock always counts them.</summary>
    public static async Task<List<Guid>> ChangedAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<PayRunEmployee> rows, CancellationToken ct, bool otherEmploymentEitherWay = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(rows);
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            return []; // S1.82a (R-2105): its tax is provisional and stored nowhere a year to date is read from; the month's regular run works it out and is checked
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);

        // Who could be concerned: people (a rehired one with the earlier employment, as the tax calculator counts them) with a result of another run of this period, or of an earlier period of the tax year
        // that was worked out, cancelled or reversed since this run was made. In an ordinary month that is nobody.
        var concerned = await (from m in db.Set<PayRunEmployee>().AsNoTracking()
                               join e in db.Set<Employment>().AsNoTracking() on m.EmploymentId equals e.Id
                               join e2 in db.Set<Employment>().AsNoTracking() on new { e.PersonId, e.CompanyId } equals new { e2.PersonId, e2.CompanyId }
                               join res in db.Set<PayResult>().AsNoTracking() on e2.Id equals res.EmploymentId
                               join other in db.Set<PayRun>().AsNoTracking() on res.PayRunId equals other.Id
                               join p in db.Set<PayPeriod>().AsNoTracking() on res.PayPeriodId equals p.Id
                               where m.PayRunId == run.Id && m.Status != "excluded" && other.Id != run.Id && !PayRunKinds.NotIncome.Contains(other.Kind) && res.TaxYear == period.TaxYear && p.StartDate <= period.StartDate
                                     && (p.Id == period.Id || res.UpdatedAt >= run.CreatedAt || (other.Status == "cancelled" && other.UpdatedAt >= run.CreatedAt)
                                         || db.Set<PayResultReversal>().Any(v => v.ResultId == res.Id && v.ReversedAt >= run.CreatedAt))
                               select m.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        // Nor may somebody be missed whose result is gone since: taken out of an earlier month's open run, or left incomplete by it (review E2).
        var gone = await (from m in db.Set<PayRunEmployee>().AsNoTracking()
                          join e in db.Set<Employment>().AsNoTracking() on m.EmploymentId equals e.Id
                          join e2 in db.Set<Employment>().AsNoTracking() on new { e.PersonId, e.CompanyId } equals new { e2.PersonId, e2.CompanyId }
                          join was in db.Set<PayRunEmployee>().AsNoTracking() on e2.Id equals was.EmploymentId
                          join other in db.Set<PayRun>().AsNoTracking() on was.PayRunId equals other.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on other.PayPeriodId equals p.Id
                          where m.PayRunId == run.Id && m.Status != "excluded" && other.Id != run.Id && !PayRunKinds.NotIncome.Contains(other.Kind) && p.TaxYear == period.TaxYear && p.StartDate < period.StartDate && was.UpdatedAt >= run.CreatedAt
                                && !db.Set<PayResult>().Any(res => res.PayRunId == was.PayRunId && res.EmploymentId == was.EmploymentId)
                          select m.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        concerned = [.. concerned.Union(gone)];
        if (concerned.Count == 0)
        {
            return [];
        }

        var startMonth = await db.Set<PayGroup>().AsNoTracking().Where(g => g.Id == run.PayGroupId).Select(g => g.TaxYearStartMonth).FirstAsync(ct).ConfigureAwait(false);
        var used = rows.ToDictionary(r => r.EmploymentId);
        var changed = new List<Guid>();
        foreach (var batch in concerned.Where(used.ContainsKey).Order().Chunk(Batch))
        {
            var request = new StatutoryFreezeRequest(run.CompanyId, run.Id, period.Id, period.TaxYear, period.PeriodNo, period.StartDate, period.EndDate, batch);
            var yearStart = PayPeriodRules.TaxYearStart(period.TaxYear, startMonth);
            var now = await TaxCalculator.YearToDateAsync(db, request, [.. batch], yearStart, [], ct).ConfigureAwait(false);
            var without = otherEmploymentEitherWay ? await TaxCalculator.YearToDateAsync(db, request, [.. batch], yearStart, [], ct, ownMonthOnly: true).ConfigureAwait(false) : now;
            foreach (var id in batch)
            {
                if (Used(used[id]) is not { Problem: null } frozen)
                {
                    continue; // no income tax was worked out for this person
                }

                if (!Same(frozen, now, id) && !Same(frozen, without, id))
                {
                    changed.Add(id);
                }
            }
        }

        return changed;

        static bool Same(TaxFrozen frozen, Dictionary<Guid, (IReadOnlyList<TaxYearToDateLine> Lines, int Paid, decimal SeparateIncome, decimal SeparateTax)> stands, Guid id)
        {
            var (lines, _, income, tax) = stands.GetValueOrDefault(id, ([], 0, 0m, 0m));
            return TaxYearToDate.Same(frozen.YearToDate, lines) && frozen.SeparateIncomeEarlier == income && frozen.SeparateTaxEarlier == tax;
        }
    }

    /// <summary>What the income tax of the employee's result was worked out from.</summary>
    private static TaxFrozen? Used(PayRunEmployee row) =>
        row.Snapshot.RootElement.ValueKind == JsonValueKind.Object
        && PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(row.Snapshot)).Statutory.TryGetValue(TaxCalculation.IncomeTaxFlag, out var element) && element.ValueKind == JsonValueKind.Object
            ? element.Deserialize<TaxFrozen>(PaySnapshotCodec.Options)
            : null;
}
