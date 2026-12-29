using System.Data.Common;
using System.Globalization;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The moves of a separation's life that the service, the approval's end and the held withdrawal share (slice S1.25b Build items 4 and 6; FR-HRM-ONB-03, -04, FR-XM-29): acceptance (the
/// employment goes on notice, the offboarding checklist is made, the leaver's open approval tasks are announced to HR for hand-over), closing (rejected or withdrawn before acceptance: nothing
/// changes in the employment) and withdrawing an accepted one (back to active, the offboarding checklist cancelled). It runs inside the caller's transaction and saves what it changes.
/// </summary>
internal sealed class SeparationLifecycle(HrmDbContext db, EmploymentApplier applier, ChecklistLauncher launcher, IWorkflowQueries approvals)
{
    /// <summary>The separation is accepted (by the route's last approval, or at once when HR records an exit without a route).</summary>
    public async Task AcceptAsync(Separation separation, DbTransaction? transaction, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(separation);
        var employment = await LockedEmploymentAsync(separation.EmploymentId, ct).ConfigureAwait(false);
        separation.Status = SeparationStatuses.Accepted;
        separation.AcceptedAt = now;
        EmploymentApplier.Bump(separation, now, actor);
        if (employment.Status == "active")
        {
            employment.Status = "on_notice";
            EmploymentApplier.Bump(employment, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var anchor = separation.LastWorkingDay ?? today;
        var launched = await launcher.LaunchAsync(employment, ChecklistStatuses.Offboarding, null, separation.Id, anchor, today, now, actor, transaction, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var open = 0;
        if (employment.UserRef is { } user)
        {
            open = (await approvals.OpenApprovalsOfAsync(user, transaction, ct).ConfigureAwait(false)).TasksToDecide.Count;
        }

        applier.RaiseFor(SeparationEvents.Accepted, SeparationEvents.AggregateType, separation.Id, now, actor, Payload(separation, employment, extra: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["checklist_started"] = launched.Checklist is not null,
        }));
        if (open > 0)
        {
            applier.RaiseFor(SeparationEvents.HandoverNeeded, SeparationEvents.AggregateType, separation.Id, now, actor, Payload(separation, employment, extra: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["open_tasks"] = open.ToString(CultureInfo.InvariantCulture),
            }));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A separation that waited for acceptance ends as rejected or withdrawn; the employment is untouched.</summary>
    public async Task CloseAsync(Separation separation, string status, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(separation);
        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == separation.EmploymentId, ct).ConfigureAwait(false);
        separation.Status = status;
        EmploymentApplier.Bump(separation, now, actor);
        var payload = Payload(separation, employment, extra: new Dictionary<string, object?>(StringComparer.Ordinal) { ["outcome"] = status });
        KeepFromPerson(payload, separation, employment, await OwnRows.UsersOfAsync(db, employment.PersonId, ct).ConfigureAwait(false));
        applier.RaiseFor(SeparationEvents.Closed, SeparationEvents.AggregateType, separation.Id, now, actor, payload);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>An accepted separation is withdrawn before its last working day (Q10): the employment is active again and the offboarding checklist is cancelled.</summary>
    public async Task WithdrawAcceptedAsync(Separation separation, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(separation);
        var employment = await LockedEmploymentAsync(separation.EmploymentId, ct).ConfigureAwait(false);
        separation.Status = SeparationStatuses.Withdrawn;
        EmploymentApplier.Bump(separation, now, actor);
        if (employment.Status == "on_notice")
        {
            employment.Status = "active";
            EmploymentApplier.Bump(employment, now, actor);
        }

        foreach (var checklist in await db.Set<Checklist>().Where(c => c.SeparationId == separation.Id && c.Status == ChecklistStatuses.Open).ToListAsync(ct).ConfigureAwait(false))
        {
            checklist.Status = ChecklistStatuses.Cancelled;
            EmploymentApplier.Bump(checklist, now, actor);
        }

        applier.RaiseFor(SeparationEvents.Closed, SeparationEvents.AggregateType, separation.Id, now, actor, Payload(separation, employment, extra: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["outcome"] = SeparationStatuses.Withdrawn,
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An exit HR recorded that was not accepted is never announced to the person (R-1748): they are not named, and they are kept out when their role or a customer's rule names them (R-1752).
    /// </summary>
    public static void KeepFromPerson(Dictionary<string, object?> payload, Separation separation, Employment employment, IReadOnlyCollection<Guid> users)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(separation);
        ArgumentNullException.ThrowIfNull(employment);
        if (!MyExitRules.SentByPerson(separation.Kind, separation.CreatedBy, employment.UserRef))
        {
            payload["employee_user_id"] = null;
            payload["withheld_from"] = users;
        }
    }

    private async Task<Employment> LockedEmploymentAsync(Guid employmentId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {employmentId} for update", ct).ConfigureAwait(false);
        var employment = await db.Set<Employment>().FirstAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        await db.Entry(employment).ReloadAsync(ct).ConfigureAwait(false);
        return employment;
    }

    /// <summary>The notification payload of a separation event (snake_case; ids and texts the catalogue shows, never a personal detail).</summary>
    public static Dictionary<string, object?> Payload(Separation s, Employment e, Dictionary<string, object?>? extra = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(e);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["separation_id"] = s.Id,
            ["employment_id"] = e.Id,
            ["company_id"] = s.CompanyId,
            ["employee_no"] = e.EmployeeNo,
            ["employee_user_id"] = e.UserRef,
            ["kind"] = s.Kind,
            ["last_working_day"] = s.LastWorkingDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            ["link"] = $"/people/separations/{s.Id}",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                payload[key] = value;
            }
        }

        return payload;
    }
}
