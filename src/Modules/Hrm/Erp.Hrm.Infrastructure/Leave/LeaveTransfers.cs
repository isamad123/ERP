using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compensation;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.LoanTransfer;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>One leave type of the old employment in a transfer: its balance on the last day, the choice and what was or will be posted. <c>Worked</c>: earned by the days or hours worked.</summary>
internal sealed record LeaveTransferItem(Guid LeaveTypeId, string Code, int LeaveYear, decimal Balance, string Choice, Guid? TargetTypeId, string Status, Guid SourceId, bool Worked);

/// <summary>A day after the last one that the old company still holds: leave taken (with its request), or an entry that added or took leave.</summary>
internal sealed record LeaveAfterLastDay(Guid LeaveTypeId, string Code, DateOnly Date, string Kind, decimal Quantity, string? RequestNo);

/// <summary>
/// The leave side of a transfer between companies (slice S1.32 Build item 14, FR-XM-30, CR-095; replaces <c>hrm.todo_leave_ledger_transfer()</c>). On the
/// first employment's last day, each leave type's balance (expiring leave gone) follows the choice recorded on the transfer (<c>carry_over.leave</c>):
/// <c>carry</c> posts <c>transfer_out</c> on the old employment and <c>transfer_in</c> on the new one with the same source (the type of the new company
/// with the same code; a type with no match is listed for HR and nothing is posted for it until HR maps it); <c>encash</c> posts an
/// <c>encashment</c> that payroll pays (<see cref="ILeaveEncashments"/>); <c>lapse</c> posts a <c>lapse</c>. A negative balance moves with <c>carry</c>
/// and is otherwise listed for HR (final settlement). Every entry is posted once (the ledger's unique index), so running it again posts nothing new.
/// </summary>
internal static class LeaveTransfers
{
    public const string Source = "hrm.leave_transfer";
    private const int MostDays = 10;

    /// <summary>The entries that say something of a day itself: an expiry, a payout and a carry-over do not.</summary>
    private static readonly string[] Counted = ["usage", "adjustment", "accrual", "grant", "comp_off_earned"];

    public const string Posted = "posted";
    public const string NeedsMapping = "needs_mapping";
    public const string NegativeLeft = "negative_left";

    public const string WaitingYearEnd = "waiting_year_end";

    /// <summary>Leave earned by the days or hours worked: the last month counts once its attendance is locked, so the type waits until the old company's last payroll is final (R-2550).</summary>
    public const string WaitingPayroll = "waiting_payroll";

    public static Guid SourceIdOf(Guid eventId, Guid leaveTypeId, Guid? lotId = null) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"hrm.leave_transfer|{eventId:D}|{leaveTypeId:D}{(lotId is { } l ? "|" + l.ToString("D") : string.Empty)}"))).AsSpan(0, 16));

    /// <summary>The source of a further part of the same type (R-2550): the number of entries before it tells the parts apart.</summary>
    private static Guid FurtherSourceIdOf(Guid sourceId, int entriesBefore) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"hrm.leave_transfer|{sourceId:D}|further|{entriesBefore}"))).AsSpan(0, 16));

    /// <summary>The separation event of a transfer from the employment (in force), or null.</summary>
    public static async Task<EmploymentEvent?> SeparationAsync(HrmDbContext db, Guid fromEmploymentId, CancellationToken ct)
    {
        var events = await db.Set<EmploymentEvent>().AsNoTracking()
            .Where(x => x.EmploymentId == fromEmploymentId && x.Kind == EmploymentApplier.SeparationKind && x.Status == "effective").ToListAsync(ct).ConfigureAwait(false);
        return events.FirstOrDefault(x => EmploymentApplier.NextEmployment(x) is not null);
    }

    /// <summary>
    /// What the transfer does with each leave type of the old employment (computed, then compared with what the ledger already holds). A type with a
    /// balance in an earlier leave year that its year-end has not closed waits for it (<c>waiting_year_end</c>, review S1.32b finding 5): the year-end
    /// carries that balance into the last day's year first, then the transfer moves it. A type earned by the days or hours worked moves what is there at once and waits (<c>waiting_payroll</c>)
    /// for the last month's part until the old company's last payroll is final; what came since is then due again, into the type the first part went to (R-2550).
    /// </summary>
    public static async Task<List<LeaveTransferItem>> PlanAsync(HrmDbContext db, IServiceProvider services, Employment from, Employment to, EmploymentEvent separation, CancellationToken ct)
    {
        var choice = TransferApplier.CarryOver(separation)?.Leave ?? "carry";
        var lastDay = separation.EffectiveDate.AddDays(-1);
        var policies = new LeavePolicyReader(PolicyResolver.For(db, services));
        var years = new LeaveYearSetting(services.GetRequiredService<ISettings>());
        var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == from.CompanyId && !t.IsDeleted).OrderBy(t => t.Code).ToListAsync(ct).ConfigureAwait(false);
        var targets = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == to.CompanyId && !t.IsDeleted && t.IsActive).ToListAsync(ct).ConfigureAwait(false);
        var marker = Marker(separation);
        var payrollFinal = await LoanTransfers.PayrollFinalAsync(db, from.Id, lastDay, ct).ConfigureAwait(false);
        var items = new List<LeaveTransferItem>();
        foreach (var type in types)
        {
            var rules = (await policies.AtAsync(from.Id, lastDay, ct).ConfigureAwait(false))?.For(type.Code);
            var year = await years.YearAsync(from.CompanyId, rules, lastDay, ct).ConfigureAwait(false);
            var lines = await LeaveBalances.LinesAsync(db, from.Id, type.Id, year.Year, ct).ConfigureAwait(false);
            var sourceId = SourceIdOf(separation.Id, type.Id);
            var moved = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.SourceType == Source && x.EmploymentId == from.Id && x.LeaveTypeId == type.Id && x.Reason == marker)
                .Select(x => new { x.Id, x.Quantity, x.SourceId }).ToListAsync(ct).ConfigureAwait(false);
            var posted = moved.Count > 0;
            var worked = type.IsActive && rules?.Entitlement.IsWorked == true;
            var waits = worked && !payrollFinal;
            var left = posted && !worked ? 0m : LeaveLots.Project(UpTo(lines, lastDay, [.. moved.Select(m => m.Id)]), lastDay).Closing;
            var earlier = posted ? null : await EarlierOpenYearAsync(db, from, type, year.Year, ct).ConfigureAwait(false);
            if (left == 0m && !posted && !waits && earlier is null)
            {
                continue;
            }

            var target = targets.FirstOrDefault(t => string.Equals(t.Code, type.Code, StringComparison.OrdinalIgnoreCase) && t.Counting == type.Counting && t.Unit == type.Unit)?.Id;
            if (posted && choice == "carry")
            {
                var sources = moved.Select(m => m.SourceId).ToList();
                target = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.SourceType == Source && x.EmploymentId == to.Id && x.Kind == "transfer_in" && sources.Contains(x.SourceId))
                    .Select(x => (Guid?)x.LeaveTypeId).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? target; // also the type HR chose
            }

            var status = earlier is not null ? WaitingYearEnd
                : left == 0m ? (waits ? WaitingPayroll : Posted)
                : choice == "carry" ? (target is null ? NeedsMapping : "due")
                : left > 0m ? "due"
                : waits ? WaitingPayroll : NegativeLeft;
            var balance = left != 0m ? left : -moved.Sum(m => m.Quantity);
            items.Add(new LeaveTransferItem(type.Id, type.Code, year.Year, balance, choice, choice == "carry" ? target : null, status, sourceId, worked));
        }

        return items;
    }

    /// <summary>An earlier leave year of the employment and type with a balance and no confirmed year-end, or null.</summary>
    private static async Task<int?> EarlierOpenYearAsync(HrmDbContext db, Employment from, LeaveType type, int year, CancellationToken ct)
    {
        var earlier = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == from.Id && x.LeaveTypeId == type.Id && x.LeaveYear < year)
            .Select(x => x.LeaveYear).Distinct().OrderBy(y => y).ToListAsync(ct).ConfigureAwait(false);
        foreach (var y in earlier)
        {
            if (!await LeaveYearEnds.ClosedAsync(db, from.CompanyId, type.Id, y, ct).ConfigureAwait(false)
                && await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == from.Id && x.LeaveTypeId == type.Id && x.LeaveYear == y).SumAsync(x => x.Quantity, ct).ConfigureAwait(false) != 0m)
            {
                return y;
            }
        }

        return null;
    }

    /// <summary>The entries up to the last day, and those the transfer has written itself as of that day (a payout may be dated in a later month, R-304).</summary>
    private static IEnumerable<LotLine> UpTo(IEnumerable<LotLine> lines, DateOnly lastDay, HashSet<Guid> own) =>
        lines.Where(l => l.Date <= lastDay || own.Contains(l.Id)).Select(l => l.Date <= lastDay ? l : l with { Date = lastDay });

    /// <summary>The reason every entry of one transfer carries (its employment event), so a type counts as moved once whatever its pairs.</summary>
    private static string Marker(EmploymentEvent separation) => "transfer:" + separation.Id.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>
    /// Posts one item (the expiries due by the last day first, so the old year adds up); false when it was already posted. A carry moves each lot still
    /// usable with its own expiry as a pair of its own, and the rest as one pair (review S1.32b finding 5). Only leave earned by the days or hours worked is posted again: what has come since, whole,
    /// as a further pair (R-2550); worked out under the lock from what is left, so nothing goes twice.
    /// </summary>
    public static async Task<bool> PostAsync(HrmDbContext db, IServiceProvider services, Employment from, Employment to, EmploymentEvent separation, LeaveTransferItem item, Guid? target,
        DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var lastDay = separation.EffectiveDate.AddDays(-1);
        var marker = Marker(separation);
        await LeaveLedgerStore.LockAsync(db, from.Id, item.LeaveTypeId, ct).ConfigureAwait(false);
        var earlier = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.SourceType == Source && x.EmploymentId == from.Id && x.LeaveTypeId == item.LeaveTypeId && x.Reason == marker)
            .Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        if (earlier.Count > 0 && !item.Worked)
        {
            return false;
        }

        // What goes in a further part has a source of its own, a lot too: the same lot may have something left again when HR takes a used day back (R-2555).
        var sourceId = earlier.Count == 0 ? item.SourceId : FurtherSourceIdOf(item.SourceId, earlier.Count);
        Guid LotSource(Guid lot) => SourceIdOf(separation.Id, item.LeaveTypeId, lot) is var first && earlier.Count == 0 ? first : FurtherSourceIdOf(first, earlier.Count);

        var lines = await LeaveBalances.LinesAsync(db, from.Id, item.LeaveTypeId, item.LeaveYear, ct).ConfigureAwait(false);
        var projection = LeaveLots.Project(UpTo(lines, lastDay, [.. earlier]), lastDay);
        foreach (var expiry in projection.Expiries)
        {
            await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, expiry.On, expiry.Kind, -expiry.Quantity, null, LeaveLots.ExpirySource, LeaveLots.ExpirySourceId(expiry.LotId), "expired", now, actor, ct).ConfigureAwait(false);
        }

        var balance = projection.Closing;
        if (balance == 0m)
        {
            return false;
        }

        // What moves or is paid was there on the last day: what lapsed of it afterwards, because the move was recorded late, comes back to the old company first (R-3234).
        if (balance > 0m || (item.Choice == "carry" && target is not null))
        {
            await LeaveExpiries.TakeBackAsync(db, from.Id, item.LeaveTypeId, item.LeaveYear, lastDay, onlyWhileNegative: false, now, actor, ct).ConfigureAwait(false);
        }

        switch (item.Choice)
        {
            case "carry" when target is { } into:
                var rules = (await new LeavePolicyReader(PolicyResolver.For(db, services)).AtAsync(to.Id, separation.EffectiveDate, ct).ConfigureAwait(false))
                    ?.For((await db.Set<LeaveType>().AsNoTracking().FirstAsync(t => t.Id == into, ct).ConfigureAwait(false)).Code);
                var year = await new LeaveYearSetting(services.GetRequiredService<ISettings>()).YearAsync(to.CompanyId, rules, separation.EffectiveDate, ct).ConfigureAwait(false);
                await LeaveLedgerStore.LockAsync(db, to.Id, into, ct).ConfigureAwait(false);
                var lots = projection.Open.Where(l => l.ExpiresOn >= separation.EffectiveDate).ToList();
                foreach (var ending in projection.Open.Where(l => l.ExpiresOn < separation.EffectiveDate))
                {
                    // usable only up to the last day: it lapses there and does not move
                    await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, lastDay, ending.Kind == "comp_off_earned" ? "comp_off_expired" : "lapse", -ending.Remaining, null, Source,
                        LotSource(ending.LotId), marker, now, actor, ct).ConfigureAwait(false);
                }

                foreach (var lot in lots)
                {
                    var lotSource = LotSource(lot.LotId);
                    await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, lastDay, "transfer_out", -lot.Remaining, null, Source, lotSource, marker, now, actor, ct).ConfigureAwait(false);
                    await InsertAsync(db, to.CompanyId, to.Id, into, year.Year, separation.EffectiveDate, "transfer_in", lot.Remaining, lot.ExpiresOn, Source, lotSource, marker, now, actor, ct).ConfigureAwait(false);
                }

                var rest = balance - projection.Open.Sum(l => l.Remaining);
                if (rest != 0m)
                {
                    await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, lastDay, "transfer_out", -rest, null, Source, sourceId, marker, now, actor, ct).ConfigureAwait(false);
                    await InsertAsync(db, to.CompanyId, to.Id, into, year.Year, separation.EffectiveDate, "transfer_in", rest, null, Source, sourceId, marker, now, actor, ct).ConfigureAwait(false);
                }

                return true;
            case "encash" when balance > 0m:
                // Paid out by payroll: dated in the next open payroll period when the last day is locked (S1.31, R-304).
                await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, await Attendance.AttendancePeriodQueries.OpenDateAsync(db, from.Id, lastDay, ct).ConfigureAwait(false),
                    "encashment", -balance, null, Source, sourceId, marker, now, actor, ct).ConfigureAwait(false);
                return true;
            case "lapse" when balance > 0m:
                await InsertAsync(db, from.CompanyId, from.Id, item.LeaveTypeId, item.LeaveYear, lastDay, "lapse", -balance, null, Source, sourceId, marker, now, actor, ct).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Posts every item of a transfer from the employment that is due now (when the move takes effect, once a year-end it waited for applied, when the old company's last payroll is final, and in the monthly job). First the accruals the monthly job has not posted yet: the job runs
    /// after the move takes effect, and what it adds later would stay behind (R-2378). Last the money the old company set aside for the person (<see cref="ReleaseLiabilityAsync"/>).
    /// </summary>
    public static async Task<int> PostDueAsync(HrmDbContext db, IServiceProvider services, Guid fromEmploymentId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var separation = await SeparationAsync(db, fromEmploymentId, ct).ConfigureAwait(false);
        if (separation is null || EmploymentApplier.NextEmployment(separation) is not { } next)
        {
            return 0;
        }

        var from = await db.Set<Employment>().AsNoTracking().FirstAsync(x => x.Id == fromEmploymentId, ct).ConfigureAwait(false);
        var to = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == next, ct).ConfigureAwait(false);
        if (to is null)
        {
            return 0;
        }

        await LeaverAccruals.PostAsync(db, services, from, now, actor, ct).ConfigureAwait(false);
        var posted = 0;
        foreach (var item in await PlanAsync(db, services, from, to, separation, ct).ConfigureAwait(false))
        {
            if (item.Status == "due" && await PostAsync(db, services, from, to, separation, item, item.TargetTypeId, now, actor, ct).ConfigureAwait(false))
            {
                posted++;
            }
        }

        await MoveLatenessAsync(db, services, from, to, separation, now, actor, ct).ConfigureAwait(false);
        await ReleaseLiabilityAsync(db, services, from, to, separation, now, actor, ct).ConfigureAwait(false);
        return posted;
    }

    /// <summary>
    /// Leave for lateness that a correction of a closed month gave back, or took again, after the last day (R-3818, R-3823): it follows the leave that moved. Each such entry of the old company goes into the
    /// type the leave went to by a further pair, dated on the entry's day and posted once. What was usable only until a day keeps that day, as the first pairs do. It stays where nothing moves: the leave was
    /// paid out or lapsed, the type waits for HR's mapping or for a year-end (then it goes along when that is done), or the leave year in the new company is closed. Answers the entries that stay.
    /// </summary>
    public static async Task<List<LeaveLedger>> MoveLatenessAsync(HrmDbContext db, IServiceProvider services, Employment from, Employment to, EmploymentEvent separation, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var late = await LatenessAsync(db, from, separation, ct).ConfigureAwait(false);
        if (late.Count == 0)
        {
            return [];
        }

        var lastDay = separation.EffectiveDate.AddDays(-1);
        var items = await PlanAsync(db, services, from, to, separation, ct).ConfigureAwait(false);
        var carried = to.Status != "separated" && (TransferApplier.CarryOver(separation)?.Leave ?? "carry") == "carry"; // somebody who has left the new company as well: HR decides
        var policies = new LeavePolicyReader(PolicyResolver.For(db, services));
        var years = new LeaveYearSetting(services.GetRequiredService<ISettings>());
        var stay = new List<LeaveLedger>();
        foreach (var type in late.GroupBy(l => l.Entry.LeaveTypeId).OrderBy(g => g.Key))
        {
            await LeaveLedgerStore.LockAsync(db, from.Id, type.Key, ct).ConfigureAwait(false);
            var item = items.Find(i => i.LeaveTypeId == type.Key);
            var target = !carried || item?.Status is NeedsMapping or WaitingYearEnd ? null : item is not null ? item.TargetTypeId : await SameTypeAsync(db, type.Key, to.CompanyId, ct).ConfigureAwait(false);
            var oldRules = (await policies.AtAsync(from.Id, lastDay, ct).ConfigureAwait(false))?.For(await CodeAsync(db, type.Key, ct).ConfigureAwait(false));
            var lastYear = (await years.YearAsync(from.CompanyId, oldRules, lastDay, ct).ConfigureAwait(false)).Year;
            foreach (var (entry, taken) in type)
            {
                // Leave of a year before the last day's is carried by that year's end first, and goes along with the rest.
                if (target is not { } into || entry.LeaveYear != lastYear)
                {
                    stay.Add(entry);
                    continue;
                }

                var rules = (await policies.AtAsync(to.Id, entry.EntryDate, ct).ConfigureAwait(false))?.For(await CodeAsync(db, into, ct).ConfigureAwait(false));
                var year = await years.YearAsync(to.CompanyId, rules, entry.EntryDate, ct).ConfigureAwait(false);
                if (await LeaveYearEnds.ClosedAsync(db, to.CompanyId, into, year.Year, ct).ConfigureAwait(false))
                {
                    stay.Add(entry);
                    continue;
                }

                await LeaveLedgerStore.LockAsync(db, to.Id, into, ct).ConfigureAwait(false);
                var rest = entry.Quantity;
                foreach (var (lot, quantity) in entry.Quantity > 0m ? await LotsOfAsync(db, from.Id, taken, lastDay, ct).ConfigureAwait(false) : [])
                {
                    var part = Math.Min(rest, quantity);
                    if (part <= 0m || lot.ExpiresOn < entry.EntryDate)
                    {
                        continue; // ran out since: it comes back as leave that does not, as in one company (LeaveLots)
                    }

                    await PairAsync(entry, into, year.Year, part, lot.ExpiresOn, LatenessSourceIdOf(entry.Id, lot.LotId)).ConfigureAwait(false);
                    rest -= part;
                }

                if (rest != 0m)
                {
                    await PairAsync(entry, into, year.Year, rest, null, LatenessSourceIdOf(entry.Id)).ConfigureAwait(false);
                }
            }
        }

        return stay;

        // A reason of its own: these pairs stand after the last day, like the entry they move, so what the move itself reckons up to that day never sees them.
        async Task PairAsync(LeaveLedger entry, Guid into, int year, decimal quantity, DateOnly? expires, Guid source)
        {
            var reason = Marker(separation) + ":lateness";
            await InsertAsync(db, from.CompanyId, from.Id, entry.LeaveTypeId, entry.LeaveYear, entry.EntryDate, "transfer_out", -quantity, null, Source, source, reason, now, actor, ct).ConfigureAwait(false);
            await InsertAsync(db, to.CompanyId, to.Id, into, year, entry.EntryDate, "transfer_in", quantity, expires, Source, source, reason, now, actor, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The entries for lateness after the last day that corrections made for deductions up to that day and that no pair has moved yet, each with the entry that first took the leave.</summary>
    private static async Task<List<(LeaveLedger Entry, LeaveLedger Taken)>> LatenessAsync(HrmDbContext db, Employment from, EmploymentEvent separation, CancellationToken ct)
    {
        var first = separation.EffectiveDate;
        var entries = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == from.Id && x.SourceType == LeavePenaltyUsage.Source && x.EntryDate >= first)
            .OrderBy(x => x.EntryDate).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            return [];
        }

        var late = new List<(LeaveLedger Entry, LeaveLedger Taken)>();
        foreach (var root in await db.Set<AttendancePenalty>().AsNoTracking().Where(p => p.EmploymentId == from.Id && p.WorkDate < first && p.LeaveEntryId != null).Select(p => p.LeaveEntryId).ToListAsync(ct).ConfigureAwait(false))
        {
            if (await LeavePenaltyUsage.TakenAsync(db, root, ct).ConfigureAwait(false) is { } taken)
            {
                var own = taken.Select(t => t.Entry.Id).ToHashSet();
                late.AddRange(entries.Where(e => e.Id != taken[0].Entry.Id && (own.Contains(e.Id) || (e.ReversesEntryId is { } r && own.Contains(r)))).Select(e => (e, taken[0].Entry)));
            }
        }

        var moved = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == from.Id && x.SourceType == Source && x.EntryDate >= first)
            .GroupBy(x => x.SourceId!.Value).Select(g => g.Key).ToListAsync(ct).ConfigureAwait(false);
        var open = new List<(LeaveLedger Entry, LeaveLedger Taken)>();
        foreach (var x in late)
        {
            var lots = x.Entry.Quantity > 0m ? await LotsOfAsync(db, from.Id, x.Taken, first.AddDays(-1), ct).ConfigureAwait(false) : [];
            if (!moved.Contains(LatenessSourceIdOf(x.Entry.Id)) && !lots.Exists(l => moved.Contains(LatenessSourceIdOf(x.Entry.Id, l.Lot.LotId))))
            {
                open.Add(x);
            }
        }

        return open;
    }

    /// <summary>What the entry took of leave usable only until a day: the lots still open on the last day with it and without it.</summary>
    private static async Task<List<(OpenLot Lot, decimal Quantity)>> LotsOfAsync(HrmDbContext db, Guid employmentId, LeaveLedger taken, DateOnly lastDay, CancellationToken ct)
    {
        var moves = await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == employmentId && x.LeaveTypeId == taken.LeaveTypeId && x.SourceType == Source).Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        var lines = (await LeaveBalances.LinesAsync(db, employmentId, taken.LeaveTypeId, taken.LeaveYear, ct).ConfigureAwait(false))
            .Where(l => l.Date <= lastDay && l.ReversesEntryId != taken.Id && !moves.Contains(l.Id)).ToList();
        var with = LeaveLots.Project(lines, lastDay).Open.ToDictionary(l => l.LotId, l => l.Remaining);
        return [.. LeaveLots.Project(lines.Where(l => l.Id != taken.Id), lastDay).Open.Select(l => (l, l.Remaining - with.GetValueOrDefault(l.LotId))).Where(l => l.Item2 > 0m)];
    }

    private static Guid LatenessSourceIdOf(Guid entryId, Guid? lotId = null) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"hrm.leave_transfer|lateness|{entryId:D}{(lotId is { } l ? "|" + l.ToString("D") : string.Empty)}"))).AsSpan(0, 16));

    private static Task<string> CodeAsync(HrmDbContext db, Guid typeId, CancellationToken ct) => db.Set<LeaveType>().AsNoTracking().Where(t => t.Id == typeId).Select(t => t.Code).FirstAsync(ct);

    /// <summary>The active leave type of the company with the same code, counting and unit, or null.</summary>
    private static async Task<Guid?> SameTypeAsync(HrmDbContext db, Guid typeId, Guid companyId, CancellationToken ct)
    {
        var type = await db.Set<LeaveType>().AsNoTracking().FirstAsync(t => t.Id == typeId, ct).ConfigureAwait(false);
        return (await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == companyId && !t.IsDeleted && t.IsActive && t.Counting == type.Counting && t.Unit == type.Unit).ToListAsync(ct).ConfigureAwait(false))
            .Find(t => string.Equals(t.Code, type.Code, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>
    /// The old company releases what it set aside and does not owe any more (R-2379 as amended). The gratuity goes with the service: carried over, the new company owes it from its first day on. The leave goes
    /// with the leave: it is released once no type waits any more (R-2380), also when the service did not go along, so HR's mapping and the last payroll ask again.
    /// </summary>
    public static async Task ReleaseLiabilityAsync(HrmDbContext db, IServiceProvider services, Employment from, Employment to, EmploymentEvent separation, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var settled = (await PlanAsync(db, services, from, to, separation, ct).ConfigureAwait(false)).All(i => i.Status is Posted or NegativeLeft);
        await MovedLiability.ReleaseAsync(db, from, separation.EffectiveDate.AddDays(-1), gratuity: TransferApplier.CarryOver(separation)?.Service == "keep", leave: settled, now, actor, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What the old company still holds of days after the last one (R-2553): each day of approved leave, and every other entry that adds or takes leave. It never goes along: HR sees it and enters in the new
    /// company what is right.
    /// </summary>
    public static async Task<List<LeaveAfterLastDay>> AfterLastDayAsync(HrmDbContext db, Employment old, EmploymentEvent separation, CancellationToken ct)
    {
        var first = separation.EffectiveDate;
        var days = await (from d in db.Set<LeaveRequestDay>().AsNoTracking()
                          join r in db.Set<LeaveRequest>().AsNoTracking() on d.LeaveRequestId equals r.Id
                          join t in db.Set<LeaveType>().AsNoTracking() on r.LeaveTypeId equals t.Id
                          where d.EmploymentId == old.Id && d.LeaveDate >= first && (r.Status == "approved" || r.Status == "cancel_requested")
                          select new LeaveAfterLastDay(t.Id, t.Code, d.LeaveDate, "usage", -d.Quantity, r.RequestNo)).ToListAsync(ct).ConfigureAwait(false);
        var entries = await (from x in db.Set<LeaveLedger>().AsNoTracking()
                             join t in db.Set<LeaveType>().AsNoTracking() on x.LeaveTypeId equals t.Id
                             where x.EmploymentId == old.Id && x.EntryDate >= first && Counted.Contains(x.Kind) && x.SourceType != LeaveUsage.Source && x.SourceType != Source
                                   && (x.SourceType != LeavePenaltyUsage.Source || db.Set<AttendancePenalty>().Any(p => p.LeaveEntryId == x.Id)) // taken again by a correction: below
                                   && x.ReversesEntryId == null && !db.Set<LeaveLedger>().Any(r => r.ReversesEntryId == x.Id)
                             select new LeaveAfterLastDay(t.Id, t.Code, x.EntryDate, x.Kind, x.Quantity, null)).ToListAsync(ct).ConfigureAwait(false);
        // Leave for lateness that a correction gave back or took again and that did not go along (R-3818): HR sees it here, whatever the reason.
        var lateness = (await LatenessAsync(db, old, separation, ct).ConfigureAwait(false)).Select(x => x.Entry).ToList();
        var codes = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == old.CompanyId).ToDictionaryAsync(t => t.Id, t => t.Code, ct).ConfigureAwait(false);
        return [.. days.Concat(entries).Concat(lateness.Select(x => new LeaveAfterLastDay(x.LeaveTypeId, codes[x.LeaveTypeId], x.EntryDate, x.Kind, x.Quantity, null))).OrderBy(x => x.Date).ThenBy(x => x.Code, StringComparer.Ordinal).ThenBy(x => x.Kind, StringComparer.Ordinal)];
    }

    /// <summary>Tells HR once of the move that days after the last one stay in the old company (R-2553): the days, and no type and no reason of any leave.</summary>
    public static async Task TellAfterLastDayAsync(HrmDbContext db, Guid fromEmploymentId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        if (await SeparationAsync(db, fromEmploymentId, ct).ConfigureAwait(false) is not { } separation
            || await db.Set<OutboxMessage>().AsNoTracking().AnyAsync(m => m.EventType == LeaveEvents.TransferAfterLastDay && m.AggregateId == separation.Id, ct).ConfigureAwait(false))
        {
            return;
        }

        var from = await db.Set<Employment>().AsNoTracking().FirstAsync(x => x.Id == fromEmploymentId, ct).ConfigureAwait(false);
        var days = (await AfterLastDayAsync(db, from, separation, ct).ConfigureAwait(false)).Select(x => x.Date).Distinct().ToList();
        if (days.Count == 0)
        {
            return;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = LeaveEvents.TransferAfterLastDay, AggregateType = "hrm.employment_events", AggregateId = separation.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["employment_id"] = from.Id, ["employee_no"] = from.EmployeeNo, ["company_id"] = from.CompanyId, ["last_day"] = Iso(separation.EffectiveDate.AddDays(-1)),
                ["days"] = string.Join(", ", days.Take(MostDays).Select(Iso)) + (days.Count > MostDays ? ", \u2026" : string.Empty), ["link"] = $"/time/leave-admin/ledger?employment={from.Id:D}",
            }),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static Task<int> InsertAsync(HrmDbContext db, Guid company, Guid employment, Guid type, int year, DateOnly date, string kind, decimal quantity, DateOnly? expires, string source, Guid sourceId,
        string reason, DateTimeOffset now, Guid actor, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.leave_ledger (id, company_id, employment_id, leave_type_id, leave_year, entry_date, kind, quantity, expires_on, source_type, source_id,
                                          policy_version_id, reverses_entry_id, reason, created_at, created_by)
            values ({Guid.CreateVersion7(now)}, {company}, {employment}, {type}, {year}, {date}, {kind}, {quantity}, {expires}, {source}, {sourceId}, null, null, {reason}, {now}, {actor})
            on conflict (source_type, source_id, kind, leave_type_id) where source_id is not null do nothing
            """, ct);
}

/// <summary>
/// The transfer's leave carry-over when the first employment ends (consumer of <c>hrm.employee_separated</c> with a next employment; FR-XM-30): every
/// item that can be posted is posted in the dispatcher's transaction; types waiting for HR's mapping are left for <c>/api/hrm/employments/{id}/leave-transfer</c>.
/// It asks again for the people of a payroll run that became final (<c>hrm.pay_run.finalized</c>), as the loans do: the leave of the last month worked is known only then (R-2550).
/// </summary>
public sealed class LeaveTransferConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => "hrm.leave_transfer";

    public bool Accepts(string eventType) => eventType is EmploymentEvents.EmployeeSeparated or PayRunEvents.Finalized;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(transaction);
        var p = message.Payload;
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        if (message.EventType == PayRunEvents.Finalized)
        {
            var run = p.GetProperty("pay_run_id").GetGuid();
            await using var paid = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
            var people = await paid.Set<Employment>().AsNoTracking()
                .Where(e => e.Status == "separated" && paid.Set<PayRunEmployee>().Any(x => x.PayRunId == run && x.EmploymentId == e.Id) && paid.Set<Employment>().Any(next => next.PreviousEmploymentId == e.Id))
                .OrderBy(e => e.Id).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var id in people)
            {
                await LeaveTransfers.PostDueAsync(paid, services, id, clock.UtcNow, actor, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!p.TryGetProperty("nextEmploymentId", out var n) || n.ValueKind != JsonValueKind.String || !Guid.TryParse(n.GetString(), out _))
        {
            return; // not a transfer between companies
        }

        var employment = p.GetProperty("employmentId").GetGuid();
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await LeaveTransfers.PostDueAsync(db, services, employment, clock.UtcNow, actor, cancellationToken).ConfigureAwait(false);
        await LeaveTransfers.TellAfterLastDayAsync(db, employment, clock.UtcNow, actor, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>HR's view and mapping of a transfer's leave (FR-XM-30): what was posted per type and the types waiting for a mapping.</summary>
internal sealed class LeaveTransferService(HrmDbContext db, IServiceProvider services, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope) : ILeaveTransferService
{
    public const string NoTransfer = "errors.hrm.leave.transfer.none";
    public const string NotMappable = "errors.hrm.leave.transfer.not_mappable";
    public const string TargetInvalid = "errors.hrm.leave.transfer.target";

    public async Task<PeopleResult> GetAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LeavePermissions.LedgerRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var found = await FindAsync(employmentId, "read", cancellationToken).ConfigureAwait(false);
        if (found.Refusal is { } refusal)
        {
            return refusal;
        }

        var (from, to, separation) = (found.From!, found.To!, found.Separation!);
        var items = await LeaveTransfers.PlanAsync(db, services, from, to, separation, cancellationToken).ConfigureAwait(false);
        var targets = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == to.CompanyId && !t.IsDeleted && t.IsActive).OrderBy(t => t.Code)
            .Select(t => new { leaveTypeId = t.Id, code = t.Code, counting = t.Counting, unit = t.Unit }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            fromEmploymentId = from.Id,
            toEmploymentId = to.Id,
            eventId = separation.Id,
            lastDay = separation.EffectiveDate.AddDays(-1),
            choice = TransferApplier.CarryOver(separation)?.Leave ?? "carry",
            items = items.Select(i => new { leaveTypeId = i.LeaveTypeId, code = i.Code, leaveYear = i.LeaveYear, balance = i.Balance, choice = i.Choice, targetTypeId = i.TargetTypeId, status = i.Status }).ToList(),
            afterLastDay = (await LeaveTransfers.AfterLastDayAsync(db, from, separation, cancellationToken).ConfigureAwait(false))
                .Select(x => new { leaveTypeId = x.LeaveTypeId, code = x.Code, date = x.Date, kind = x.Kind, quantity = x.Quantity, requestNo = x.RequestNo }).ToList(),
            targets,
        });
    }

    public async Task<PeopleResult> MapAsync(Guid employmentId, LeaveTransferMapInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LeavePermissions.LedgerPost, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var found = await FindAsync(employmentId, "post", cancellationToken).ConfigureAwait(false);
        if (found.Refusal is { } refusal)
        {
            return refusal;
        }

        var (from, to, separation) = (found.From!, found.To!, found.Separation!);
        if (await OwnEmployment.IsAsync(db, from, actor.UserId, cancellationToken).ConfigureAwait(false) || await OwnEmployment.IsAsync(db, to, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(LeaveLedgerService.OwnLeave); // R-3230: which type one's own days become is somebody else's decision
        }

        if (input.Maps is not { Count: > 0 } maps || maps.Any(m => m.FromLeaveTypeId is null || m.ToLeaveTypeId is null))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["maps"] = [PersonService.Required] });
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var items = await LeaveTransfers.PlanAsync(db, services, from, to, separation, cancellationToken).ConfigureAwait(false);
        var posted = 0;
        foreach (var map in maps)
        {
            var item = items.FirstOrDefault(i => i.LeaveTypeId == map.FromLeaveTypeId);
            if (item is null || item.Status != LeaveTransfers.NeedsMapping)
            {
                return PeopleResult.Conflict(NotMappable, new Dictionary<string, object?> { ["leaveTypeId"] = map.FromLeaveTypeId });
            }

            var fromType = await db.Set<LeaveType>().AsNoTracking().FirstAsync(t => t.Id == item.LeaveTypeId, cancellationToken).ConfigureAwait(false);
            var target = await db.Set<LeaveType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == map.ToLeaveTypeId && t.CompanyId == to.CompanyId && t.IsActive && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
            if (target is null || target.Counting != fromType.Counting || target.Unit != fromType.Unit)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["maps"] = [TargetInvalid] });
            }

            if (await LeaveTransfers.PostAsync(db, services, from, to, separation, item, target.Id, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false))
            {
                posted++;
            }
        }

        await LeaveTransfers.MoveLatenessAsync(db, services, from, to, separation, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
        await LeaveTransfers.ReleaseLiabilityAsync(db, services, from, to, separation, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { posted });
    }

    /// <summary>The transfer an employment is part of (as the old or the new one), within the caller's scope on both.</summary>
    private async Task<(Employment? From, Employment? To, EmploymentEvent? Separation, PeopleResult? Refusal)> FindAsync(Guid employmentId, string action, CancellationToken ct)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == employmentId, ct).ConfigureAwait(false);
        if (e is null)
        {
            return (null, null, null, PeopleResult.NotFound);
        }

        var fromId = e.PreviousEmploymentId ?? e.Id;
        var from = fromId == e.Id ? e : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == fromId, ct).ConfigureAwait(false);
        var separation = from is null ? null : await LeaveTransfers.SeparationAsync(db, from.Id, ct).ConfigureAwait(false);
        var toId = separation is null ? null : EmploymentApplier.NextEmployment(separation);
        var to = toId is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == toId, ct).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        foreach (var x in new[] { from, to }.Where(x => x is not null))
        {
            if (!await scope.AllowsAsync(new LeaveLedger { CompanyId = x!.CompanyId, EmploymentId = x.Id }, LeaveLedgerAccess.Scope, action, source, ct).ConfigureAwait(false))
            {
                return (null, null, null, PeopleResult.NotFound);
            }
        }

        return from is null || to is null || separation is null ? (null, null, null, PeopleResult.Conflict(NoTransfer)) : (from, to, separation, null);
    }
}
