using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compensation;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// Claims whose salary does not come (part G29, A33, R-3931; FR-HRM-EXP-05, EXP-06, FR-HRM-CMP-05, FR-XM-27): when the regular run of a month is locked, every claim, expense or benefit, that waits for this
/// month for somebody the run left out goes to the next open month. The waiting payroll input is held, cancelled and written again, never edited (R-2133), in the transaction of the lock, so a claim has one live
/// input before and after and no run ever sees two.
/// <para>
/// A claim stays where it is, and is named to payroll as before (<see cref="ClaimInputProvider.LeftOutAsync"/>), when another run pays the person this very month (a final settlement, a correction), when the
/// person has left before the next month, when a cancellation of the input waits for a second person, or when there is no next open month in the claim's currency. A person then moves it by hand.
/// </para>
/// </summary>
internal static class ClaimsMovingOn
{
    private static readonly string[] PaysTheMonth = [PayRunKinds.Regular, PayRunKinds.Correction, PayRunKinds.FinalSettlement];

    /// <summary>The number of claims moved. The run is saved as locked before, so its own month is no longer an open one.</summary>
    public static async Task<int> AtLockAsync(HrmDbContext db, IServiceProvider services, PayRun run, DateOnly today, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.Regular)
        {
            return 0;
        }

        var cancelling = await PayInputsHeld.CancellingAsync(db, services, run.PayPeriodId, ct).ConfigureAwait(false);
        var waiting = await db.Set<PayInput>().AsNoTracking()
            .Where(i => i.PayPeriodId == run.PayPeriodId && i.Status == "pending" && i.ForRunId == null && ClaimInputProvider.Sources.Contains(i.SourceType) && i.SourceId != null && !cancelling.Contains(i.Id)
                && !db.Set<PayRunEmployee>().Any(m => m.EmploymentId == i.EmploymentId && m.Status != "excluded"
                    && db.Set<PayRun>().Any(r => r.Id == m.PayRunId && r.PayPeriodId == run.PayPeriodId && r.Status != "cancelled" && PaysTheMonth.Contains(r.Kind))))
            .Select(i => new { i.Id, i.EmploymentId, i.SourceType, SourceId = i.SourceId!.Value, i.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return 0;
        }

        // Where each person's next salary is, once for all their claims of a currency.
        var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
        var next = new Dictionary<(Guid, string), Guid>();
        foreach (var key in waiting.Select(w => (w.EmploymentId, w.CurrencyCode)).Distinct())
        {
            if ((await ExpensePayrollInputs.NextPeriodAsync(db, key.EmploymentId, key.CurrencyCode, today, ct).ConfigureAwait(false)).PeriodId is { } period
                && await ComesAsync(db, key.EmploymentId, period, start, ct).ConfigureAwait(false))
            {
                next[key] = period;
            }
        }

        // The claims first, in one order, then their inputs: as every other change of what a claim pays. What changed since the first look is left alone.
        var moving = waiting.Where(w => next.ContainsKey((w.EmploymentId, w.CurrencyCode))).ToList();
        var expenseIds = moving.Where(w => w.SourceType == ExpenseEvents.PayInputSource).Select(w => w.SourceId).ToArray();
        var benefitIds = moving.Where(w => w.SourceType != ExpenseEvents.PayInputSource).Select(w => w.SourceId).ToArray();
        var expenses = (await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = any({expenseIds}) order by id for update").ToListAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var benefits = (await db.Set<BenefitClaim>().FromSqlInterpolated($"select * from hrm.benefit_claims where id = any({benefitIds}) order by id for update").ToListAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var inputIds = moving.Select(w => w.Id).ToArray();
        var inputs = await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = any({inputIds}) order by id for update").ToListAsync(ct).ConfigureAwait(false);
        var written = new List<(PayInput Old, PayInput New)>();
        foreach (var old in inputs.Where(i => i.Status == "pending"))
        {
            var period = next[(old.EmploymentId, old.CurrencyCode)];
            decimal amount;
            if (expenses.GetValueOrDefault(old.SourceId!.Value) is { } claim)
            {
                if (claim.PayInputId != old.Id || claim.Status != "approved" || claim.PaymentStatus != "pending")
                {
                    continue;
                }

                amount = ClaimPayableRules.Payable(claim.ApprovedTotal ?? 0m, claim.CompanyPaidTotal, claim.AdvanceAppliedTotal);
            }
            else if (benefits.GetValueOrDefault(old.SourceId.Value) is { } benefit && benefit.PayInputId == old.Id && benefit.Status == BenefitRules.Approved && benefit.PaymentStatus == "pending")
            {
                amount = BenefitClaimPayments.StillPays(benefit);
            }
            else
            {
                continue;
            }

            written.Add((old, ExpensePayrollInputs.New(old.CompanyId, old.EmploymentId, old.CurrencyCode, old.SourceType, old.SourceId.Value, old.ComponentId, period, amount, null, now, user)));
            old.Status = "cancelled";
            EmploymentApplier.Bump(old, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the cancelled ones first: one live input per claim and component
        db.AddRange(written.Select(w => w.New));
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // then the new ones: the claims refer to them
        foreach (var (old, input) in written)
        {
            if (expenses.GetValueOrDefault(old.SourceId!.Value) is { } claim)
            {
                claim.PayInputId = input.Id;
                claim.PayPeriodId = input.PayPeriodId;
                EmploymentApplier.Bump(claim, now, user);
            }
            else
            {
                var benefit = benefits[old.SourceId.Value];
                benefit.PayInputId = input.Id;
                benefit.PayPeriodId = input.PayPeriodId;
                EmploymentApplier.Bump(benefit, now, user);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return written.Count;
    }

    /// <summary>Whether that salary comes: the month does not lie before the one just locked, and the person has not left before it begins.</summary>
    private static async Task<bool> ComesAsync(HrmDbContext db, Guid employmentId, Guid periodId, DateOnly locked, CancellationToken ct)
    {
        var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == periodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
        return start >= locked && !await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && (e.SeparationDate < start
            || db.Set<Separation>().Any(s => s.EmploymentId == e.Id && (s.Status == "accepted" || s.Status == "completed") && s.LastWorkingDay < start)), ct).ConfigureAwait(false);
    }
}
