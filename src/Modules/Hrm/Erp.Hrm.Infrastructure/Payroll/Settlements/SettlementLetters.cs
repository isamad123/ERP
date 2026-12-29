using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// What becomes of a final settlement when one of its two letters is cancelled or made anew on the page of letters (R-3521, FR-HRM-PAY-27, FR-XM-05): the settlement lets a cancelled letter go in the same transaction, so "Make
/// documents" works again, and takes the one that is issued in its place. Once the leaver has accepted the settlement its letters stay. The database holds the same rule (hrm.tg_final_settlements_lock); the settlement's row version
/// decides between a cancelling and an acceptance at the same moment.
/// </summary>
internal static class SettlementLetters
{
    /// <summary>Whether the leaver has accepted the settlement that holds this letter.</summary>
    public static async Task<bool> AcceptedAsync(HrmDbContext db, EmployeeLetter letter, CancellationToken ct) =>
        await OfAsync(db, letter, ct).ConfigureAwait(false) is { AcknowledgedAt: not null } row && Holds(row, letter.Id);

    /// <summary>After the letter was cancelled and saved, in the same transaction: the settlement no longer names it.</summary>
    public static async Task LetGoAsync(HrmDbContext db, EmployeeLetter letter, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (await OfAsync(db, letter, ct).ConfigureAwait(false) is not { Status: SettlementStatuses.Approved or SettlementStatuses.Paid } row || !Holds(row, letter.Id))
        {
            return;
        }

        if (row.StatementLetterId == letter.Id)
        {
            row.StatementLetterId = null;
            row.StatementDocumentId = null;
        }
        else
        {
            row.FinalLetterId = null;
        }

        EmploymentApplier.Bump(row, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A letter of the settlement is being issued: it takes the empty place, or the place of a cancelled one. Saved by the caller, with the letter.</summary>
    public static async Task TakeAsync(HrmDbContext db, EmployeeLetter letter, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        if (await OfAsync(db, letter, ct).ConfigureAwait(false) is not { Status: SettlementStatuses.Approved or SettlementStatuses.Paid, AcknowledgedAt: null } row)
        {
            return;
        }

        var statement = letter.LetterType == SettlementEvents.StatementLetterType;
        if (await LiveAsync(db, statement ? row.StatementLetterId : row.FinalLetterId, ct).ConfigureAwait(false) is not null)
        {
            return;
        }

        if (statement)
        {
            row.StatementLetterId = letter.Id;
            row.StatementDocumentId = letter.GeneratedDocumentId;
        }
        else
        {
            row.FinalLetterId = letter.Id;
        }

        EmploymentApplier.Bump(row, now, user);
    }

    /// <summary>The letter a settlement names, unless it was cancelled.</summary>
    public static async Task<Guid?> LiveAsync(HrmDbContext db, Guid? letterId, CancellationToken ct) =>
        letterId is { } id && await db.Set<EmployeeLetter>().AsNoTracking().AnyAsync(l => l.Id == id && l.Status != LetterStatuses.Cancelled, ct).ConfigureAwait(false) ? id : null;

    private static bool Holds(FinalSettlement row, Guid letter) => row.StatementLetterId == letter || row.FinalLetterId == letter;

    private static async Task<FinalSettlement?> OfAsync(HrmDbContext db, EmployeeLetter letter, CancellationToken ct) =>
        letter is { SourceType: SettlementEvents.SourceType, SourceId: { } id, LetterType: SettlementEvents.StatementLetterType or SettlementEvents.FinalLetterType }
            ? await db.Set<FinalSettlement>().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false)
            : null;
}
