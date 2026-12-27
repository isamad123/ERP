using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>
/// The change history of a week that is not sent, or of a correction that was given up, is its person's only (slice S1.90, R-2732, R-2791), as the week itself is. A record that is not found is
/// refused too.
/// </summary>
internal sealed class TimesheetHistoryGate(HrmDbContext db, ICurrentActor actor) : IRecordValueGate
{
    public string EntityType => "hrm.timesheets";

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var user = actor.UserId;
        var shown = await db.Set<Timesheet>().AsNoTracking()
            .Where(t => ids.Contains(t.Id) && (!TimesheetData.Private.Contains(t.Status) || db.Set<Employment>().Any(e => e.Id == t.EmploymentId && e.UserRef == user)))
            .Select(t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Except(shown).ToHashSet();
    }
}

/// <summary>
/// Entries change only while their week is a draft (a database rule), so whatever the change log holds about an entry was written in a draft: its values are the person's only (R-2732, R-2791).
/// That an entry was made, changed or removed, when and by whom, stays visible; the hours that count are read in the week and in the reports. An entry taken out has no row any more: refused too.
/// </summary>
internal sealed class TimesheetEntryHistoryGate(HrmDbContext db, ICurrentActor actor) : IRecordValueGate
{
    public string EntityType => "hrm.timesheet_entries";

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var user = actor.UserId;
        var own = await db.Set<TimesheetEntry>().AsNoTracking().Where(n => ids.Contains(n.Id) && db.Set<Employment>().Any(e => e.Id == n.EmploymentId && e.UserRef == user))
            .Select(n => n.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Except(own).ToHashSet();
    }
}
