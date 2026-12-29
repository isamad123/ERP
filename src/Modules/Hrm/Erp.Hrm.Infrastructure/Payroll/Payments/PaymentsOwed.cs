using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payments;

/// <summary>
/// What is still owed after a payment was refused (G23, R-3632 to R-3634; FR-HRM-PAY-25, FR-XM-05). A line that was replaced never changes, so a repayment that is cancelled leaves its own line as
/// the one that waits; paid again, that line names the new one. <b>Every reader that asks "what must be paid again" uses <see cref="Waiting"/></b>: the run's total, the coverage, the list of
/// failed payments, the payroll workspace, paying again and the answer to an expense claim.
/// </summary>
internal static class PaymentsOwed
{
    /// <summary>
    /// The lines that wait to be paid again: refused by the bank, or in a cancelled repayment, and not replaced by another line; never of a reversed result (review S1.39b finding 13: its
    /// correction run pays), nor of one whose other lines already pay it in full (a released salary that a later run's batch took over).
    /// </summary>
    public static IQueryable<PaymentLine> Waiting(HrmDbContext db, IQueryable<PaymentLine> lines) =>
        lines.Where(l => l.ReissuedInLineId == null
                         && ((l.Status == "failed" && l.BatchStatus != "cancelled") || (l.BatchStatus == "cancelled" && db.Set<PaymentLine>().Any(o => o.CompanyId == l.CompanyId && o.ReissuedInLineId == l.Id)))
                         && !db.Set<PayResultReversal>().Any(v => v.ResultId == l.ResultId)
                         && (db.Set<PaymentLine>().Where(o => o.ResultId == l.ResultId && o.Status != "failed" && o.Status != "reissued" && o.BatchStatus != "cancelled").Sum(o => (decimal?)o.Amount) ?? 0m) + l.Amount
                            <= db.Set<PayResult>().Where(r => r.Id == l.ResultId).Select(r => r.Net).First());

    /// <summary>For each waiting line the line the bank refused: itself, or, for a line of a cancelled repayment, the refused one it was to replace.</summary>
    public static async Task<Dictionary<Guid, PaymentLine>> RefusedAsync(HrmDbContext db, IReadOnlyCollection<PaymentLine> waiting, CancellationToken ct)
    {
        var refused = waiting.ToDictionary(l => l.Id);
        while (refused.Where(p => p.Value.BatchStatus == "cancelled").Select(p => p.Value.Id).ToList() is { Count: > 0 } open)
        {
            var before = await db.Set<PaymentLine>().AsNoTracking().Where(l => l.ReissuedInLineId != null && open.Contains(l.ReissuedInLineId.Value)).ToDictionaryAsync(l => l.ReissuedInLineId!.Value, ct).ConfigureAwait(false);
            foreach (var (id, line) in refused.Where(p => p.Value.BatchStatus == "cancelled").ToList())
            {
                refused[id] = before[line.Id]; // a line waits in a cancelled batch only when another one names it (Waiting)
            }
        }

        return refused;
    }

    /// <summary>The account a refused line would be paid to now: the one of the same place in the person's order, else the one that takes the rest.</summary>
    public static EmployeeBankAccount? AccountNow(PaymentLine line, IReadOnlyDictionary<Guid, EmployeeBankAccount> before, IEnumerable<EmployeeBankAccount> inForce)
    {
        if (line.BankAccountId is not { } id || !before.TryGetValue(id, out var was))
        {
            return null;
        }

        var accounts = inForce.ToList();
        return accounts.Find(a => a.Priority == was.Priority) ?? accounts.Find(a => a.SplitKind == "remainder");
    }

    /// <summary>Whether the bank would be asked for the very payment it refused: the same account, written the same way.</summary>
    public static bool SameAccount(PaymentLine refused, EmployeeBankAccount now, IFieldEncryptor enc) =>
        PaymentTargets.Same(
            new PaymentTarget(refused.PaymentMode, refused.BankId, Plain(refused.Iban, PaymentBatchService.IbanPurpose, enc), Plain(refused.AccountNumber, PaymentBatchService.NumberPurpose, enc), refused.AccountTitle),
            new PaymentTarget(now.PaymentMode, now.BankId, Plain(now.Iban, BankAccountPlanner.IbanPurpose, enc), Plain(now.AccountNumber, BankAccountPlanner.NumberPurpose, enc), now.AccountTitle));

    private static string? Plain(byte[]? cipher, string purpose, IFieldEncryptor enc)
    {
        try
        {
            return cipher is null ? null : Encoding.UTF8.GetString(enc.Decrypt(cipher, purpose));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
