using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// What an <c>expense_payment</c> or <c>held_release</c> run reserved, through its life (slice S1.62b Build items 9 and 10): released again when the run is cancelled before its
/// review or an employee is taken out of it (the claims wait for another run, their reserved inputs are cancelled; the holds wait again), marked paid by the run when it locks
/// (a hold becomes <c>released_paid</c>), and given back to <c>released</c> when that run is reopened. Each runs in the caller's transaction; the database rules check every move.
/// </summary>
internal static class PaymentRunSources
{
    /// <summary>Whether the run's kind reserves claims or holds.</summary>
    public static bool Reserves(PayRun run) => run.Kind is PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease;

    /// <summary>Lets go of the run's claims and holds, of every employee or of the ones named (the run is still before its review or is being cancelled).</summary>
    public static async Task ReleaseAsync(HrmDbContext db, PayRun run, IReadOnlyCollection<Guid>? employmentIds, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (!Reserves(run))
        {
            return;
        }

        var claims = db.Set<ExpenseClaim>().Where(c => c.PaymentRunId == run.Id);
        var inputs = db.Set<PayInput>().Where(i => i.ForRunId == run.Id && Expenses.ClaimInputProvider.Sources.Contains(i.SourceType) && i.Status == "pending");
        var holds = db.Set<SalaryHold>().Where(h => h.ReleaseRunId == run.Id);
        if (employmentIds is not null)
        {
            var ids = employmentIds.ToList();
            claims = claims.Where(c => ids.Contains(c.EmploymentId));
            inputs = inputs.Where(i => ids.Contains(i.EmploymentId));
            holds = holds.Where(h => ids.Contains(h.EmploymentId));
        }

        foreach (var input in await inputs.ToListAsync(ct).ConfigureAwait(false))
        {
            input.Status = "cancelled";
            EmploymentApplier.Bump(input, now, user);
        }

        foreach (var claim in await claims.ToListAsync(ct).ConfigureAwait(false))
        {
            claim.PaymentRunId = null;
            claim.PayPeriodId = null;
            EmploymentApplier.Bump(claim, now, user);
        }

        await Compensation.BenefitClaimPayments.ReleaseAsync(db, run, employmentIds, now, user, ct).ConfigureAwait(false); // G8
        foreach (var hold in await holds.ToListAsync(ct).ConfigureAwait(false))
        {
            hold.ReleaseRunId = null;
            EmploymentApplier.Bump(hold, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>At the lock of a held-release run (its status saved as locked first): every hold it pays is <c>released_paid</c>. Returns how many.</summary>
    public static async Task<int> LockedAsync(HrmDbContext db, PayRun run, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.HeldRelease)
        {
            return 0;
        }

        var holds = await db.Set<SalaryHold>().Where(h => h.ReleaseRunId == run.Id && h.Status == "released").ToListAsync(ct).ConfigureAwait(false);
        foreach (var hold in holds)
        {
            hold.Status = "released_paid";
            EmploymentApplier.Bump(hold, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return holds.Count;
    }

    /// <summary>At the reopen of a held-release run (its status and reason saved first): its holds are <c>released</c> again, still reserved for it.</summary>
    public static async Task ReopenedAsync(HrmDbContext db, PayRun run, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.HeldRelease)
        {
            return;
        }

        foreach (var hold in await db.Set<SalaryHold>().Where(h => h.ReleaseRunId == run.Id && h.Status == "released_paid").ToListAsync(ct).ConfigureAwait(false))
        {
            hold.Status = "released";
            EmploymentApplier.Bump(hold, now, user);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
