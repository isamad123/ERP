using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>What became of a leave deduction: the usage entry posted, or the reason (a localization key) none was.</summary>
internal sealed record PenaltyLeavePosting(Guid? LeaveTypeId, Guid? EntryId, string? ProblemKey);

/// <summary>
/// Leave deducted for lateness (slice S1.29 Build item 7, FR-HRM-ATT-13, through the leave ledger of S1.32): one <c>usage</c> entry of the penalty's
/// units on the company's leave type with the policy's code, dated on the late day, in that day's leave year, naming the penalty as its source
/// (the ledger's unique index posts it once). A waiver or a cancellation gives it back by one <c>usage_reversal</c> (FR-XM-06). The entry takes
/// the employment-and-type lock like every ledger write. A missing or retired leave type, or a closed leave year, posts nothing and says so; the
/// balance may go below zero, as HR sees on the balance (recorded ruling, CR-089 S1.29b detail).
/// </summary>
internal static class LeavePenaltyUsage
{
    public const string Source = "hrm.attendance_penalty";

    public static async Task<PenaltyLeavePosting> PostAsync(
        HrmDbContext db, IServiceProvider services, Employment e, Guid penaltyId, DateOnly date, string leaveTypeCode, decimal units, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == e.CompanyId && t.IsActive && !t.IsDeleted).ToListAsync(ct).ConfigureAwait(false);
        var type = types.Find(t => string.Equals(t.Code, leaveTypeCode, StringComparison.OrdinalIgnoreCase));
        if (type is null)
        {
            return new PenaltyLeavePosting(null, null, Application.Attendance.LatenessAndOvertime.PenaltyNoLeaveType);
        }

        var policy = await new LeavePolicyReader(Policies.PolicyResolver.For(db, services)).AtAsync(e.Id, date, ct).ConfigureAwait(false);
        var rules = policy?.For(type.Code);
        var year = await new LeaveYearSetting(services.GetRequiredService<ISettings>()).YearAsync(e.CompanyId, rules, date, ct).ConfigureAwait(false);
        if (await LeaveYearEnds.ClosedAsync(db, e.CompanyId, type.Id, year.Year, ct).ConfigureAwait(false))
        {
            return new PenaltyLeavePosting(type.Id, null, Application.Attendance.LatenessAndOvertime.PenaltyYearClosed);
        }

        await LeaveLedgerStore.LockAsync(db, e.Id, type.Id, ct).ConfigureAwait(false);
        var entry = new LeaveLedger
        {
            Id = Guid.CreateVersion7(now), CompanyId = e.CompanyId, EmploymentId = e.Id, LeaveTypeId = type.Id, LeaveYear = year.Year, EntryDate = date, Kind = "usage",
            Quantity = -units, SourceType = Source, SourceId = penaltyId, PolicyVersionId = policy?.Resolution.Policy?.VersionId, Reason = "attendance_penalty",
            CreatedAt = now, CreatedBy = actor,
        };
        db.Add(entry);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Entry(entry).State = EntityState.Detached;
        return new PenaltyLeavePosting(type.Id, entry.Id, null);
    }

    /// <summary>
    /// Gives a penalty's leave back (one <c>usage_reversal</c> of its entry, same leave year and date); null when it has no entry, is reversed already,
    /// or its leave year is closed (then the leave stays used: a closed year takes no entry, S1.32b). For a day of a closed month <paramref name="on"/> is the day the entry
    /// takes: the first of the next open month (G7, R-3760). Leave that was given back and taken again (<see cref="TakeAgainAsync"/>) is given back by reversing the later entry.
    /// </summary>
    public static async Task<Guid?> ReverseAsync(HrmDbContext db, Guid? entryId, string reason, DateTimeOffset now, Guid actor, CancellationToken ct, DateOnly? on = null)
    {
        // The lock first, then the check, so a waiver and the engine giving the same leave back never both post (review S1.29b finding 7).
        if (await LockedAsync(db, entryId, ct).ConfigureAwait(false) is not { } held || held[^1] is not { Reversed: false, Entry: var usage }
            || await LeaveYearEnds.ClosedAsync(db, usage.CompanyId, usage.LeaveTypeId, usage.LeaveYear, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await AddAsync(db, new LeaveLedger
        {
            Id = Guid.CreateVersion7(now), CompanyId = usage.CompanyId, EmploymentId = usage.EmploymentId, LeaveTypeId = usage.LeaveTypeId, LeaveYear = usage.LeaveYear,
            EntryDate = on is { } day && day > usage.EntryDate ? day : usage.EntryDate, Kind = "usage_reversal", Quantity = -usage.Quantity, SourceType = Source, SourceId = usage.SourceId,
            PolicyVersionId = usage.PolicyVersionId, ReversesEntryId = usage.Id, Reason = reason, CreatedAt = now, CreatedBy = actor,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes leave that a correction gave back again, because a later correction makes the deduction due once more (R-3823): the way it was given back, by an entry on the first day of the next open
    /// month in the same leave year, of the same quantity. Null when nothing was given back (or it was taken again already), so it is never taken twice, or when the leave year is closed.
    /// </summary>
    public static async Task<Guid?> TakeAgainAsync(HrmDbContext db, Guid? entryId, string reason, DateTimeOffset now, Guid actor, DateOnly on, CancellationToken ct)
    {
        if (await LockedAsync(db, entryId, ct).ConfigureAwait(false) is not { } held || held[^1] is not { Reversed: true, Entry: var last }
            || await LeaveYearEnds.ClosedAsync(db, last.CompanyId, last.LeaveTypeId, last.LeaveYear, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await AddAsync(db, new LeaveLedger
        {
            Id = Guid.CreateVersion7(now), CompanyId = last.CompanyId, EmploymentId = last.EmploymentId, LeaveTypeId = last.LeaveTypeId, LeaveYear = last.LeaveYear,
            EntryDate = on, Kind = "usage", Quantity = last.Quantity, SourceType = Source, SourceId = AgainSourceIdOf(held[0].Entry.SourceId!.Value, held.Count),
            PolicyVersionId = last.PolicyVersionId, Reason = reason, CreatedAt = now, CreatedBy = actor,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the leave of a penalty can still move (it has no entry, or the entry's leave year is open).</summary>
    public static async Task<bool> ReversibleAsync(HrmDbContext db, Guid? entryId, CancellationToken ct)
    {
        if (entryId is not { } id)
        {
            return true;
        }

        var usage = await db.Set<LeaveLedger>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return usage is null || !await LeaveYearEnds.ClosedAsync(db, usage.CompanyId, usage.LeaveTypeId, usage.LeaveYear, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The entries that took a penalty's leave, oldest first: the engine's own and one for each time it was taken again (R-3823), each with whether it was given back; only the last can still stand.
    /// Null without an entry.
    /// </summary>
    public static async Task<List<(LeaveLedger Entry, bool Reversed)>?> TakenAsync(HrmDbContext db, Guid? entryId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (entryId is not { } id || await db.Set<LeaveLedger>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) is not { SourceId: { } penalty } first)
        {
            return null;
        }

        var taken = new List<(LeaveLedger Entry, bool Reversed)>();
        for (var next = first; next is not null;)
        {
            var current = next.Id;
            var reversed = await db.Set<LeaveLedger>().AsNoTracking().AnyAsync(x => x.ReversesEntryId == current, ct).ConfigureAwait(false);
            taken.Add((next, reversed));
            var again = AgainSourceIdOf(penalty, taken.Count);
            next = reversed ? await db.Set<LeaveLedger>().AsNoTracking().FirstOrDefaultAsync(x => x.SourceType == Source && x.SourceId == again && x.Kind == "usage", ct).ConfigureAwait(false) : null;
        }

        return taken;
    }

    /// <summary>The source of the entry that takes a penalty's leave for the second, third… time: the ledger's unique index then posts each once.</summary>
    public static Guid AgainSourceIdOf(Guid penaltyId, int before) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Source}|{penaltyId:D}|again|{before}"))).AsSpan(0, 16));

    private static async Task<List<(LeaveLedger Entry, bool Reversed)>?> LockedAsync(HrmDbContext db, Guid? entryId, CancellationToken ct)
    {
        if (await TakenAsync(db, entryId, ct).ConfigureAwait(false) is not { } seen)
        {
            return null;
        }

        await LeaveLedgerStore.LockAsync(db, seen[0].Entry.EmploymentId, seen[0].Entry.LeaveTypeId, ct).ConfigureAwait(false);
        return await TakenAsync(db, entryId, ct).ConfigureAwait(false);
    }

    private static async Task<Guid?> AddAsync(HrmDbContext db, LeaveLedger entry, CancellationToken ct)
    {
        db.Add(entry);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Entry(entry).State = EntityState.Detached;
        return entry.Id;
    }
}
