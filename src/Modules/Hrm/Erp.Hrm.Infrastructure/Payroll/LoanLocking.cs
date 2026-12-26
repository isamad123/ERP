using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// The loan installments a regular run deducted, at its lock (slice S1.75b review H1, R-2180; FR-HRM-LON-03, FR-XM-30). The ledger gets a recovery only for an installment that is still open and
/// names the result line that deducted it. An installment that changed since the calculation read it (its loan moved to another company, it was put on hold) names none, so the amount
/// would leave the salary and reduce no loan. The lock then sends the run back to be calculated again (cause <c>loan_changed</c>).
/// </summary>
internal static class LoanLocking
{
    /// <summary>
    /// How many installments the results deducted that are no longer open or do not name the line. The loans of the run are held for update until the lock ends, so nothing changes
    /// between this answer and the posting. Only an employee whose deduction differs from the installments that name it is looked at in the stored snapshot.
    /// </summary>
    public static async Task<int> ChangedAsync(HrmDbContext db, PayRun run, IReadOnlyList<IStatutoryCalculator> calculators, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        if (run.Kind != PayRunKinds.Regular)
        {
            return 0; // only a regular run recovers installments
        }

        var lines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                           where r.PayRunId == run.Id && l.PeriodStart == null && db.Set<LoanType>().Any(t => t.CompanyId == run.CompanyId && t.DeductionComponentId == l.ComponentId)
                           select new { l.Id, l.ComponentId, l.Amount, r.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        if (lines.Count == 0)
        {
            return 0;
        }

        var employees = lines.Select(l => l.EmploymentId).Distinct().ToList();
        var loans = await db.Set<Loan>().AsNoTracking().Where(l => employees.Contains(l.EmploymentId) && l.Status != "applied" && l.Status != "rejected" && l.Status != "cancelled")
            .Select(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        await LoanLedger.LockAsync(db, loans, ct).ConfigureAwait(false);
        var ids = lines.Select(l => l.Id).ToList();
        var named = await db.Set<LoanInstallment>().AsNoTracking().Where(i => i.PayResultLineId != null && ids.Contains(i.PayResultLineId.Value) && (i.Status == "scheduled" || i.Status == "skipped"))
            .Select(i => new { i.Id, Line = i.PayResultLineId!.Value, Amount = i.PrincipalAmount + i.InterestAmount }).ToListAsync(ct).ConfigureAwait(false);
        var sums = named.GroupBy(i => i.Line).ToDictionary(g => g.Key, g => g.Sum(i => i.Amount));
        var differ = lines.Where(l => l.Amount != sums.GetValueOrDefault(l.Id)).Select(l => l.EmploymentId).Distinct().ToList();
        if (differ.Count == 0)
        {
            return 0;
        }

        var line = lines.ToDictionary(l => (l.EmploymentId, l.ComponentId), l => l.Id);
        var takes = named.Select(i => (i.Id, i.Line)).ToHashSet();
        var changed = 0;
        foreach (var chunk in differ.Chunk(200))
        {
            var part = chunk.ToList();
            foreach (var stored in await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && part.Contains(e.EmploymentId) && e.Status != "excluded").Select(e => e.Snapshot).ToListAsync(ct).ConfigureAwait(false))
            {
                var snapshot = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(stored));
                var used = snapshot.Inputs.Where(i => i.Provider == LoanInputProvider.ProviderCode && i.SourceId is not null && i.ComponentId is not null).ToList();
                if (used.Count > 0 && snapshot.RecoveryCapPercent is > 0m)
                {
                    // What the recovery cap carried forward was not deducted: the engine says again which ones (a pure function of the snapshot).
                    var carried = PayEngine.Calculate(snapshot, calculators).Deferred.Select(d => d.SourceId).ToHashSet();
                    used.RemoveAll(i => carried.Contains(i.SourceId));
                }

                changed += used.Count(i => line.TryGetValue((i.EmploymentId, i.ComponentId!.Value), out var id) && !takes.Contains((i.SourceId!.Value, id)));
            }
        }

        return changed;
    }
}
