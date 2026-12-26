using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.LoanTransfer;

/// <summary>One loan of the first employment: where it stands, what is left of it, and the loan of the second company once it moved.</summary>
internal sealed record LoanTransferItem(Loan Loan, LoanType Type, string State, decimal Balance, int Installments, LoanType? Target, Guid? MovedToId, string? MovedToNo);

/// <summary>
/// The loan side of a transfer between companies (slice S1.75b, FR-XM-30; R-2056, R-2067, R-2068). With the choice <c>carry</c> a loan moves once the first company's payroll of the
/// last day is final: in one transaction its ledger gets <c>transfer_out</c> for the whole balance and it ends as <c>transferred</c>; the second company gets a new, numbered loan that
/// names it, with <c>transfer_in</c> and <b>the remaining installments copied as they are</b> (principal and interest of each: nothing is worked out again), one per free period of
/// the new pay group; each company gets one accounting event. Every write is under the loan's row lock and the ledger refuses a second <c>transfer_out</c>, so running it again
/// moves nothing twice.
/// </summary>
internal static class LoanTransfers
{
    public const string Source = "hrm.loan_transfer";

    /// <summary>The kernel's word for a gap-free counter that somebody held for longer than five seconds: nothing is wrong with the move, it is tried again.</summary>
    public const string NumbersBusy = "errors.numbering.busy";

    public static readonly string[] Open = ["scheduled", "skipped", "held"];
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];
    private static readonly string[] Shown = ["applied", "approved", "active", "transferred"];

    /// <summary>The employments that ended with a move and still have a loan that is active, or approved and not paid out.</summary>
    public static IQueryable<Employment> Movers(HrmDbContext db) =>
        db.Set<Employment>().AsNoTracking().Where(e => e.Status == "separated" && db.Set<Loan>().Any(l => l.EmploymentId == e.Id && (l.Status == "active" || l.Status == "approved"))
                                                       && db.Set<Employment>().Any(next => next.PreviousEmploymentId == e.Id));

    /// <summary>The employments of a transfer the employment is part of, as the old or the new one; null when there is none in force.</summary>
    public static async Task<(Employment From, Employment To, EmploymentEvent Separation)?> FindAsync(HrmDbContext db, Guid employmentId, CancellationToken ct)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == employmentId, ct).ConfigureAwait(false);
        foreach (var id in new[] { e?.Id, e?.PreviousEmploymentId }.OfType<Guid>())
        {
            var separation = (await db.Set<EmploymentEvent>().AsNoTracking()
                    .Where(x => x.EmploymentId == id && x.Kind == EmploymentApplier.SeparationKind && x.Status == "effective").ToListAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(x => EmploymentApplier.NextEmployment(x) is not null);
            if (separation is null)
            {
                continue;
            }

            var next = EmploymentApplier.NextEmployment(separation)!.Value;
            var from = await db.Set<Employment>().AsNoTracking().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            var to = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == next, ct).ConfigureAwait(false);
            return to is null ? null : (from, to, separation);
        }

        return null;
    }

    public static async Task<List<LoanTransferItem>> PlanAsync(HrmDbContext db, IServiceProvider services, Employment first, Employment to, EmploymentEvent separation,
        IReadOnlyDictionary<Guid, Guid>? chosen, CancellationToken ct)
    {
        var loans = await (from loan in db.Set<Loan>().AsNoTracking()
                           join t in db.Set<LoanType>().AsNoTracking() on loan.LoanTypeId equals t.Id
                           where loan.EmploymentId == first.Id && Shown.Contains(loan.Status)
                           orderby loan.LoanNo
                           select new { Loan = loan, Type = t }).ToListAsync(ct).ConfigureAwait(false);
        if (loans.Count == 0)
        {
            return [];
        }

        var ids = loans.Select(l => l.Loan.Id).ToList();
        var balances = await LoanLedger.BalancesAsync(db, ids, ct).ConfigureAwait(false);
        var open = (await db.Set<LoanInstallment>().AsNoTracking().Where(i => ids.Contains(i.LoanId) && Open.Contains(i.Status)).Select(i => new { i.LoanId, i.PrincipalAmount }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(i => i.LoanId);
        var moved = await db.Set<Loan>().AsNoTracking().Where(l => l.EmploymentId == to.Id && l.TransferredFromLoanId != null).Select(l => new { l.Id, l.LoanNo, From = l.TransferredFromLoanId!.Value }).ToListAsync(ct).ConfigureAwait(false);
        var requests = await db.Set<LoanChangeRequest>().AsNoTracking().Where(r => ids.Contains(r.LoanId) && r.Status == "requested").Select(r => r.LoanId).ToListAsync(ct).ConfigureAwait(false);
        var types = await db.Set<LoanType>().AsNoTracking().Where(t => t.CompanyId == to.CompanyId && t.IsActive && !t.IsDeleted).ToListAsync(ct).ConfigureAwait(false);
        var settle = TransferApplier.CarryOver(separation)?.Loans == "settle";
        var inRun = (await db.Set<LoanInstallment>().AsNoTracking().Where(i => ids.Contains(i.LoanId) && Open.Contains(i.Status) && i.PayResultLineId != null).Select(i => i.LoanId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet(); // R-2180: a run that is not final yet has deducted it (a final one made it `deducted`)
        var fromGroup = await GroupAsync(db, first.Id, separation.EffectiveDate.AddDays(-1), ct).ConfigureAwait(false);
        var toGroup = await GroupAsync(db, to.Id, separation.EffectiveDate, ct).ConfigureAwait(false);
        var done = await PayrollDoneAsync(db, first.Id, fromGroup, separation.EffectiveDate.AddDays(-1), ct).ConfigureAwait(false);
        var recovered = await RecoveredUntilAsync(db, ids, ct).ConfigureAwait(false);
        var free = toGroup is null ? [] : await FreePeriods(db, toGroup.Id, separation.EffectiveDate).Select(p => p.StartDate).ToListAsync(ct).ConfigureAwait(false);
        var held = services.GetRequiredService<IHeldChanges>();
        var items = new List<LoanTransferItem>();
        foreach (var x in loans)
        {
            var target = chosen is not null && chosen.TryGetValue(x.Loan.Id, out var picked)
                ? types.FirstOrDefault(t => t.Id == picked && t.Kind == x.Type.Kind)
                : types.FirstOrDefault(t => t.Kind == x.Type.Kind && string.Equals(t.Code, x.Type.Code, StringComparison.OrdinalIgnoreCase));
            var balance = balances.GetValueOrDefault(x.Loan.Id);
            var rows = open[x.Loan.Id].ToList();
            var waiting = requests.Contains(x.Loan.Id)
                || (x.Loan.Status == "active" && (await held.PendingAsync(LoanEvents.ReceiptKind, x.Loan.Id, ct).ConfigureAwait(false)).Count > 0);
            var state = LoanTransferRules.Decide(new LoanTransferFacts(x.Loan.Status, settle, done && !inRun.Contains(x.Loan.Id), waiting, balance, rows.Sum(r => r.PrincipalAmount), rows.Count, x.Loan.CurrencyCode, fromGroup?.Frequency,
                target is not null, toGroup?.CurrencyCode, toGroup?.Frequency, free.Count(start => start > recovered.GetValueOrDefault(x.Loan.Id, DateOnly.MinValue))));
            var into = moved.FirstOrDefault(m => m.From == x.Loan.Id);
            items.Add(new LoanTransferItem(x.Loan, x.Type, state, balance, rows.Count, target, into?.Id, into?.LoanNo));
        }

        return items;
    }

    /// <summary>Moves every loan of the transfer that is due now, in the caller's transaction; returns how many moved.</summary>
    public static async Task<int> MoveDueAsync(HrmDbContext db, IServiceProvider services, Guid employmentId, IReadOnlyDictionary<Guid, Guid>? chosen, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        if (await FindAsync(db, employmentId, ct).ConfigureAwait(false) is not var (from, to, separation))
        {
            return 0;
        }

        // The loans are held first and read again: a recovery, a receipt or a second run of this move is before or after, never in between.
        var ids = await db.Set<Loan>().AsNoTracking().Where(l => l.EmploymentId == from.Id && l.Status == "active").Select(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return 0;
        }

        await LoanLedger.LockAsync(db, ids, ct).ConfigureAwait(false);
        var moved = 0;
        foreach (var item in (await PlanAsync(db, services, from, to, separation, chosen, ct).ConfigureAwait(false)).Where(i => i.State == LoanTransferStates.Due))
        {
            await MoveAsync(db, services, to, separation, item, now, actor, ct).ConfigureAwait(false);
            moved++;
        }

        return moved;
    }

    private static async Task MoveAsync(HrmDbContext db, IServiceProvider services, Employment to, EmploymentEvent separation, LoanTransferItem item, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var old = await db.Set<Loan>().FirstAsync(l => l.Id == item.Loan.Id, ct).ConfigureAwait(false);
        var rows = await (from i in db.Set<LoanInstallment>()
                          join p in db.Set<PayPeriod>() on i.PayPeriodId equals p.Id
                          where i.LoanId == old.Id && Open.Contains(i.Status)
                          orderby p.StartDate, i.Seq
                          select i).ToListAsync(ct).ConfigureAwait(false);
        var group = (await GroupAsync(db, to.Id, separation.EffectiveDate, ct).ConfigureAwait(false))!;
        // R-2186: one installment a month. A period of the first company that recovered one is that month's; the first copied installment waits for the next period.
        var after = (await RecoveredUntilAsync(db, [old.Id], ct).ConfigureAwait(false)).GetValueOrDefault(old.Id, DateOnly.MinValue);
        var periods = await FreePeriods(db, group.Id, separation.EffectiveDate).Where(p => p.StartDate > after).OrderBy(p => p.StartDate).Take(rows.Count).ToListAsync(ct).ConfigureAwait(false);
        var lastEntry = await db.Set<LoanTransaction>().AsNoTracking().Where(t => t.LoanId == old.Id).MaxAsync(t => (DateOnly?)t.TxnDate, ct).ConfigureAwait(false);
        var date = lastEntry is { } last && last > separation.EffectiveDate ? last : separation.EffectiveDate; // never before what the first company recovered last
        var branch = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == to.Id && a.ValidFrom <= separation.EffectiveDate && (a.ValidTo == null || a.ValidTo > separation.EffectiveDate))
            .Select(a => (Guid?)a.BranchId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // 1. The first company: the whole balance leaves and the loan ends; its open installments are kept as replaced.
        var loan = new Loan
        {
            Id = Guid.CreateVersion7(now), CompanyId = to.CompanyId, EmploymentId = to.Id, LoanTypeId = item.Target!.Id, Principal = item.Balance, CurrencyCode = old.CurrencyCode,
            InterestRate = old.InterestRate, InterestMethod = old.InterestMethod, Installments = rows.Count, StartPeriodId = periods[0].Id, GuarantorEmploymentId = null, DisbursedOn = old.DisbursedOn,
            TransferredFromLoanId = old.Id, LoanNo = string.Empty, Status = "applied", CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1,
        };
        // The dispatcher and the daily job have written audited rows in this transaction already, so a company's first series of numbers and its change-log entry go in it too, never on a second connection.
        var (numbers, number, tx) = (services.GetRequiredService<INumberAllocator>(), new NumberRequest(LoanService.NumberType, to.CompanyId, branch, date), db.Database.CurrentTransaction!.GetDbTransaction());
        await numbers.PrepareAsync(number, tx, ct).ConfigureAwait(false);
        loan.LoanNo = await numbers.AssignAsync(number, tx, ct).ConfigureAwait(false);
        db.Add(LoanLedger.Entry(old, "transfer_out", -item.Balance, date, Source, separation.Id, loan.LoanNo, now, actor));
        var onHold = rows.Select(r => r.Status == "held").ToList(); // an installment a person put on hold stays on hold: only a person releases it
        foreach (var row in rows)
        {
            row.Status = "superseded";
            EmploymentApplier.Bump(row, now, actor);
        }

        old.Status = "transferred";
        old.TransferWaiting = null;
        EmploymentApplier.Bump(old, now, actor);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // 2. The second company: the same rest as a loan of its own. The database lets a loan only move forward, so it is made as every loan is: applied, approved, active.
        db.Add(loan);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Add(LoanLedger.Entry(loan, "transfer_in", item.Balance, date, Source, separation.Id, old.LoanNo, now, actor));
        for (var n = 0; n < rows.Count; n++)
        {
            db.Add(new LoanInstallment
            {
                Id = Guid.CreateVersion7(now), CompanyId = loan.CompanyId, LoanId = loan.Id, Seq = n + 1, PayPeriodId = periods[n].Id, PrincipalAmount = rows[n].PrincipalAmount, InterestAmount = rows[n].InterestAmount,
                Status = onHold[n] ? "held" : "scheduled", ScheduleVersion = 1, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1,
            });
        }

        foreach (var status in new[] { "approved", "active" })
        {
            loan.Status = status;
            EmploymentApplier.Bump(loan, now, actor);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // 3. One accounting event in each company (R-2068).
        foreach (var (l, direction, other) in new[] { (old, "out", loan), (loan, "in", old) })
        {
            db.Add(LoanLedger.Event(LoanEvents.Transferred, l, new
            {
                loanId = l.Id, loanNo = l.LoanNo, companyId = l.CompanyId, employmentId = l.EmploymentId, direction, amount = item.Balance, currencyCode = l.CurrencyCode, txnDate = LoanLedger.Iso(date),
                otherLoanId = other.Id, otherLoanNo = other.LoanNo, otherCompanyId = other.CompanyId,
            }, now, actor));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether the first company's payroll of the last day is final (<see cref="PayrollDoneAsync"/>), for whatever else waits for it: the leave of the last month worked (R-2550).</summary>
    public static async Task<bool> PayrollFinalAsync(HrmDbContext db, Guid employmentId, DateOnly lastDay, CancellationToken ct) =>
        await PayrollDoneAsync(db, employmentId, await GroupAsync(db, employmentId, lastDay, ct).ConfigureAwait(false), lastDay, ct).ConfigureAwait(false);

    /// <summary>
    /// Whether the first company has recovered what it still could: its run of the period that holds the last day is locked, or no run holds the person and the period is closed.
    /// Without a pay group or a period on that day there is nothing to wait for.
    /// </summary>
    private static async Task<bool> PayrollDoneAsync(HrmDbContext db, Guid employmentId, PayGroup? group, DateOnly lastDay, CancellationToken ct)
    {
        var period = group is null ? null
            : await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.PayGroupId == group.Id && p.StartDate <= lastDay && p.EndDate >= lastDay, ct).ConfigureAwait(false);
        if (period is null)
        {
            return true;
        }

        var runs = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                          join r in db.Set<PayRun>().AsNoTracking() on e.PayRunId equals r.Id
                          where e.EmploymentId == employmentId && r.PayPeriodId == period.Id && r.Status != "cancelled" && e.Status != "excluded"
                                && (r.Kind == PayRunKinds.Regular || r.Kind == PayRunKinds.FinalSettlement)
                          select r.Status).ToListAsync(ct).ConfigureAwait(false);
        return runs.Count > 0 ? runs.All(s => Final.Contains(s)) : period.Status == "closed";
    }

    /// <summary>
    /// The last day of the latest pay period whose payroll recovered an installment of each loan, or of the loans it carries on (a person may move more than once); a loan nothing was
    /// recovered of is left out.
    /// </summary>
    private static async Task<Dictionary<Guid, DateOnly>> RecoveredUntilAsync(HrmDbContext db, IReadOnlyCollection<Guid> loanIds, CancellationToken ct)
    {
        var chain = loanIds.ToDictionary(id => id, id => id); // each loan of a chain, and the loan asked about
        var step = loanIds.ToList();
        while (step.Count > 0)
        {
            var earlier = await db.Set<Loan>().AsNoTracking().Where(l => step.Contains(l.Id) && l.TransferredFromLoanId != null).Select(l => new { l.Id, From = l.TransferredFromLoanId!.Value }).ToListAsync(ct).ConfigureAwait(false);
            step = [.. earlier.Where(e => chain.TryAdd(e.From, chain[e.Id])).Select(e => e.From)];
        }

        var all = chain.Keys.ToList();
        var ends = await (from i in db.Set<LoanInstallment>().AsNoTracking()
                          join l in db.Set<PayResultLine>().AsNoTracking() on i.PayResultLineId equals l.Id
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on run.PayPeriodId equals p.Id
                          where all.Contains(i.LoanId) && i.Status == "deducted"
                          select new { i.LoanId, p.EndDate }).ToListAsync(ct).ConfigureAwait(false);
        return ends.GroupBy(e => chain[e.LoanId]).ToDictionary(g => g.Key, g => g.Max(e => e.EndDate));
    }

    private static async Task<PayGroup?> GroupAsync(HrmDbContext db, Guid employmentId, DateOnly day, CancellationToken ct)
    {
        var id = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employmentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return id is null ? null : await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>The periods of the new pay group, from the one that holds the first day, that no run holds yet; an early salary run recovers no installment, so it holds none (S1.82a, as in <see cref="LoanFacts"/>).</summary>
    private static IQueryable<PayPeriod> FreePeriods(HrmDbContext db, Guid payGroupId, DateOnly firstDay) =>
        db.Set<PayPeriod>().AsNoTracking().Where(p => p.PayGroupId == payGroupId && p.EndDate >= firstDay && (p.Status == "future" || p.Status == "open")
                                                       && !db.Set<PayRun>().Any(r => r.PayPeriodId == p.Id && r.Kind != PayRunKinds.EarlySalary && r.Status != "cancelled"));
}
