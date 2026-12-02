using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// Approved advances into an advance run (slice S1.39b Build item 6, FR-HRM-PAY-15; S1.41 advances): every advance of an employee of the run (a loan of a type of kind
/// <c>advance</c>, approved, not yet paid out, in the run's currency) becomes an amount of the component the run was created with (its <c>created</c> stage entry). Only
/// advance runs are served, so no other run ever pays an advance. Reading changes nothing: the advance is paid out (disbursed, S1.41's ledger) when the run locks
/// (<see cref="PayOutAsync"/>), dated by the period's payment date.
/// </summary>
internal sealed class AdvanceInputProvider(HrmDbContext db) : IPayInputProvider
{
    public const string ProviderCode = "advances";
    public const string Source = "hrm.loans";

    public string Code => ProviderCode;

    public bool Serves(string runKind, bool full) => runKind == PayRunKinds.Advance;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.PayRunId, cancellationToken).ConfigureAwait(false);
        if (run is null || run.Kind != PayRunKinds.Advance || ComponentOf(run) is not { } component)
        {
            return [];
        }

        var advances = await ApprovedAsync(db, request.CompanyId, run.CurrencyCode, [.. request.EmploymentIds], cancellationToken).ConfigureAwait(false);
        return [.. advances.Select(a => new PayInputItem(a.EmploymentId, ProviderCode, Source, a.LoanId, ComponentId: component, Amount: a.Principal))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The component an advance run pays with, from its <c>created</c> stage entry.</summary>
    public static Guid? ComponentOf(PayRun run) =>
        PayCalculator.Entries(run.StageLog).FirstOrDefault(e => e["stage"]?.GetValue<string>() == "created")?["advanceComponentId"] is { } node
        && Guid.TryParse(node.GetValue<string>(), out var id) ? id : null;

    internal sealed record Approved(Guid LoanId, Guid EmploymentId, decimal Principal);

    /// <summary>The approved advances not yet paid out of the employees, in the currency.</summary>
    internal static async Task<List<Approved>> ApprovedAsync(HrmDbContext db, Guid companyId, string currency, List<Guid> ids, CancellationToken ct) =>
        await (from l in db.Set<Loan>().AsNoTracking()
               join t in db.Set<LoanType>().AsNoTracking() on l.LoanTypeId equals t.Id
               where l.CompanyId == companyId && ids.Contains(l.EmploymentId) && t.Kind == "advance" && l.Status == "approved" && l.DisbursedOn == null && l.CurrencyCode == currency
               orderby l.EmploymentId, l.Id
               select new Approved(l.Id, l.EmploymentId, l.Principal)).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The advances a locked run's results paid (the items of this provider in their snapshots).</summary>
    internal static async Task<List<(Guid LoanId, Guid EmploymentId)>> PaidByAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        var stored = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                            join r in db.Set<PayResult>().AsNoTracking() on new { e.PayRunId, e.EmploymentId } equals new { r.PayRunId, r.EmploymentId }
                            where e.PayRunId == runId && e.Status != "excluded"
                            select e.Snapshot).ToListAsync(ct).ConfigureAwait(false);
        return [.. stored.SelectMany(s => PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(s)).Inputs)
            .Where(i => i.Provider == ProviderCode && i.SourceId is not null).Select(i => (i.SourceId!.Value, i.EmploymentId))];
    }

    /// <summary>How many of the advances a run is about to pay are no longer approved and unpaid (paid out by another run or by hand, or cancelled since): the lock sends the run back.</summary>
    internal static async Task<int> ChangedAsync(HrmDbContext db, Guid runId, CancellationToken ct)
    {
        var paid = await PaidByAsync(db, runId, ct).ConfigureAwait(false);
        if (paid.Count == 0)
        {
            return 0;
        }

        var ids = paid.Select(p => p.LoanId).ToList();
        var loans = await db.Set<Loan>().FromSqlInterpolated($"select * from hrm.loans where id = any({ids.ToArray()}) for update").AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return ids.Count - loans.Count(l => l.Status == "approved" && l.DisbursedOn == null);
    }

    /// <summary>
    /// At the lock of an advance run, in its transaction: each advance the results paid is paid out (S1.41's disbursement: the ledger entry, status active, the
    /// date of the period's payment, the run's number as reference) and <c>hrm.loan.disbursed</c> names the run, so the journal books the payout once, with the run.
    /// </summary>
    internal static async Task<int> PayOutAsync(HrmDbContext db, PayRun run, DateOnly paymentDate, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var paid = await PaidByAsync(db, run.Id, ct).ConfigureAwait(false);
        foreach (var (loanId, _) in paid)
        {
            var loan = await db.Set<Loan>().FirstAsync(l => l.Id == loanId, ct).ConfigureAwait(false);
            db.Add(LoanLedger.Entry(loan, "disbursement", loan.Principal, paymentDate, LoanLedger.SourceLoan, loan.Id, run.RunNo, now, user));
            loan.Status = "active";
            loan.DisbursedOn = paymentDate;
            Employments.EmploymentApplier.Bump(loan, now, user);
            db.Add(LoanLedger.Event(LoanEvents.Disbursed, loan, new
            {
                loanId = loan.Id, loanNo = loan.LoanNo, companyId = loan.CompanyId, employmentId = loan.EmploymentId, loanTypeId = loan.LoanTypeId, kind = "advance",
                principal = loan.Principal, currencyCode = loan.CurrencyCode, disbursedOn = LoanLedger.Iso(paymentDate), reference = run.RunNo, installments = loan.Installments,
                payRunId = run.Id,
            }, now, user));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return paid.Count;
    }
}
