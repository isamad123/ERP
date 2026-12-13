using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// The facts behind the cause hints of a comparison (slice S1.62a, R-653): read from the module's own tables for the employees of the run, one query each, never an amount of pay.
/// A fact is a suggestion's evidence, not a conclusion. Joined and left in the period come from the employment, days of unpaid leave from the approved leave days, arrears and
/// loan components from the run's result lines, and open attendance exceptions of the period. The statutory table version is not a fact this reader can name (R-653).
/// </summary>
internal sealed class ParallelFactsReader(HrmDbContext db) : IParallelFacts
{
    public async Task<IReadOnlyDictionary<Guid, ParallelFacts>> ReadAsync(Guid payRunId, Guid companyId, DateOnly periodStart, DateOnly periodEnd, IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(employmentIds);
        var ids = employmentIds.ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && ids.Contains(e.Id))
            .Select(e => new { e.Id, e.JoiningDate, e.SeparationDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var unpaid = await db.Set<LeaveRequestDay>().AsNoTracking()
            .Where(d => d.CompanyId == companyId && ids.Contains(d.EmploymentId) && !d.IsPaid && d.RequestStatus == "approved" && d.LeaveDate >= periodStart && d.LeaveDate <= periodEnd)
            .GroupBy(d => d.EmploymentId).Select(g => new { Id = g.Key, Days = g.Sum(d => d.Quantity) }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var exceptions = await db.Set<AttendanceException>().AsNoTracking()
            .Where(x => x.CompanyId == companyId && ids.Contains(x.EmploymentId) && x.Status == "open" && x.WorkDate >= periodStart && x.WorkDate <= periodEnd)
            .GroupBy(x => x.EmploymentId).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var arrears = await db.Set<PayResultLine>().AsNoTracking().Where(l => l.CompanyId == companyId && ids.Contains(l.EmploymentId) && l.PeriodStart != null
                && db.Set<PayResult>().Any(r => r.Id == l.ResultId && r.PayRunId == payRunId))
            .Select(l => new { l.EmploymentId, l.ComponentId }).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        var loans = await (from i in db.Set<LoanInstallment>().AsNoTracking()
                           join l in db.Set<PayResultLine>().AsNoTracking() on i.PayResultLineId equals l.Id
                           join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                           where i.CompanyId == companyId && r.PayRunId == payRunId && ids.Contains(l.EmploymentId)
                           select new { l.EmploymentId, l.ComponentId }).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<Guid, ParallelFacts>();
        foreach (var e in employments)
        {
            result[e.Id] = new ParallelFacts(
                e.JoiningDate >= periodStart && e.JoiningDate <= periodEnd,
                e.SeparationDate is { } sep && sep >= periodStart && sep <= periodEnd,
                unpaid.FirstOrDefault(u => u.Id == e.Id)?.Days ?? 0m,
                arrears.Where(a => a.EmploymentId == e.Id).Select(a => a.ComponentId).ToHashSet(),
                loans.Where(a => a.EmploymentId == e.Id).Select(a => a.ComponentId).ToHashSet(),
                exceptions.FirstOrDefault(x => x.Id == e.Id)?.Count ?? 0,
                true,
                true);
        }

        return result;
    }
}
