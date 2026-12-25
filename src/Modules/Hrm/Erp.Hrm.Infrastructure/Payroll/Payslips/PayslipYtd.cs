using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// Year-to-date of a payslip (slice S1.40b Build item 9, FR-HRM-PAY-28): the sums of the same employment's results of the same tax year whose run is locked or later, up to and including the
/// slip's own period, and the same per component. The tax figures are the ones the run's statutory calculator stored on the latest result (<see cref="PayslipRules.Ytd"/>: of the latest month the one whose run was locked last); no tax rule is computed here.
/// </summary>
internal sealed class PayslipYtd(HrmDbContext db)
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public async Task<YearToDate> TotalsAsync(PayResult slip, PayPeriod period, CancellationToken ct)
    {
        var rows = await (from r in db.Set<PayResult>().AsNoTracking()
                          join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          where r.EmploymentId == slip.EmploymentId && r.TaxYear == slip.TaxYear && Final.Contains(run.Status) && p.StartDate <= period.StartDate
                                && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id) // S1.39b: a reversed result paid nothing
                                && !Erp.Hrm.Contracts.Payroll.PayRunKinds.NotIncome.Contains(run.Kind) // S1.62b: a held-salary release passes on a result already counted; S1.82a: an early payment is counted by the regular run
                          select new { r.Id, RunId = run.Id, Row = new YtdResult(p.StartDate, r.Gross, r.Deductions, r.Net, r.EmployerCost, r.TaxableIncomeYtd, r.TaxYtd, null, r.UpdatedAt) }).ToListAsync(ct).ConfigureAwait(false);
        var locked = await Stages.RunLocks.AtAsync(db, [.. rows.Select(r => r.RunId)], ct).ConfigureAwait(false);

        // S1.82a (R-2105): what a month took off as "already paid" is pay of the month, received early: not a deduction, and part of the net.
        var taken = await EarlySalary.EarlySalaryLedger.TakenByResultAsync(db, [.. rows.Select(r => r.Id)], ct).ConfigureAwait(false);
        return PayslipRules.Ytd([.. rows.Select(r => r.Row with
        {
            LockedAt = locked.GetValueOrDefault(r.RunId), Deductions = r.Row.Deductions - taken.GetValueOrDefault(r.Id), Net = r.Row.Net + taken.GetValueOrDefault(r.Id),
        })], period.StartDate);
    }

    public async Task<Dictionary<Guid, decimal>> ByComponentAsync(PayResult slip, PayPeriod period, CancellationToken ct)
    {
        var rows = await (from l in db.Set<PayResultLine>().AsNoTracking()
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          where r.EmploymentId == slip.EmploymentId && r.TaxYear == slip.TaxYear && Final.Contains(run.Status) && p.StartDate <= period.StartDate
                                && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id) // S1.39b: a reversed result paid nothing
                                && !Erp.Hrm.Contracts.Payroll.PayRunKinds.NotIncome.Contains(run.Kind) // S1.62b: a held-salary release passes on a result already counted; S1.82a: an early payment is counted by the regular run
                          group l.Amount by l.ComponentId into g
                          select new { Component = g.Key, Total = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(x => x.Component, x => x.Total);
    }
}
