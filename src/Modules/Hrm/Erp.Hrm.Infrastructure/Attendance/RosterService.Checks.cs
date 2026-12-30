using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Attendance;

internal sealed partial class RosterService
{
    public async Task<PeopleResult> ChecksAsync(Guid rosterId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ShiftPermissions.RostersRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (roster, refusal) = await LoadAsync(rosterId, "read", cancellationToken).ConfigureAwait(false);
        if (roster is null)
        {
            return refusal!;
        }

        var checks = await RunChecksAsync(roster, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            rosterId = roster.Id,
            status = roster.Status,
            errors = checks.Count(c => c.Severity == RosterChecks.Error),
            warnings = checks.Count(c => c.Severity == RosterChecks.Warning),
            messages = checks.Select(c => new
            {
                code = c.Code,
                severity = c.Severity,
                key = "hrm.roster.check." + c.Code,
                employmentId = c.EmploymentId,
                date = c.Date,
                detail = c.Detail,
            }),
        });
    }

    public Task<PeopleResult> PublishAsync(Guid rosterId, PublishRosterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return LockedAsync(rosterId, () => PublishLockedAsync(rosterId, request, cancellationToken), cancellationToken);
    }

    private async Task<PeopleResult> PublishLockedAsync(Guid rosterId, PublishRosterRequest request, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ShiftPermissions.RostersPublish, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var (roster, refusal) = await LoadAsync(rosterId, "publish", cancellationToken).ConfigureAwait(false);
        if (roster is null)
        {
            return refusal!;
        }

        if (roster.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (roster.Status != "draft")
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(NotDraft);
        }

        var lines = await db.Set<RosterLine>().Where(l => l.RosterId == roster.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (lines.Count == 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Invalid(NothingToPublish);
        }

        // Days of the caller's own in a draft are put in force only as somebody else wrote them (R-3239): a draft made before that rule may still hold some of their own hand.
        var own = await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (lines.Any(l => own.Contains(l.EmploymentId) && l.UpdatedBy == actor.UserId))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Forbidden(OwnDays);
        }

        var checks = await RunChecksAsync(roster, cancellationToken).ConfigureAwait(false);
        if (checks.Any(c => c.Severity == RosterChecks.Error))
        {
            db.ChangeTracker.Clear();
            return Failed(checks);
        }

        var now = clock.UtcNow;
        roster.Status = "published";
        roster.PublishedAt = now;
        roster.PublishedBy = actor.UserId;
        EmploymentApplier.Bump(roster, now, actor.UserId);
        foreach (var line in lines)
        {
            line.RosterStatus = "published";
            EmploymentApplier.Bump(line, now, actor.UserId);
        }

        await RaisePublishedAsync(roster, lines.GroupBy(l => l.EmploymentId).ToDictionary(g => g.Key, g => g.Min(l => l.WorkDate)), null, now, cancellationToken).ConfigureAwait(false);
        WorkOutAgain(lines.Select(l => (l.EmploymentId, l.WorkDate)), now, await applier.TodayAsync(roster.CompanyId, now, cancellationToken).ConfigureAwait(false)); // a roster published late
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refusal(pg);
        }

        var body = View(roster);
        body["people"] = lines.Select(l => l.EmploymentId).Distinct().Count();
        body["warnings"] = checks.Count;
        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    /// <summary>
    /// The planner says the draft is done (G25, R-3780; FR-HRM-ATT-07): who publishes is told once and sees the mark, until the draft changes again. Asked with the right to change the draft, and only when nothing
    /// stands in the way of publishing it.
    /// </summary>
    public Task<PeopleResult> ReadyAsync(Guid rosterId, PublishRosterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return LockedAsync(rosterId, () => ReadyLockedAsync(rosterId, request, cancellationToken), cancellationToken);
    }

    private async Task<PeopleResult> ReadyLockedAsync(Guid rosterId, PublishRosterRequest request, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(ShiftPermissions.RostersUpdate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var (roster, refusal) = await LoadAsync(rosterId, "update", ct).ConfigureAwait(false);
        if (roster is null)
        {
            return refusal!;
        }

        if (roster.Status != "draft" || roster.RowVersion != expected)
        {
            return PeopleResult.Conflict(roster.Status != "draft" ? NotDraft : PersonService.Concurrency);
        }

        if (roster.ReadyAt is not null)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: View(roster));
        }

        if (!await db.Set<RosterLine>().AsNoTracking().AnyAsync(l => l.RosterId == roster.Id, ct).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(NothingToPublish);
        }

        var checks = await RunChecksAsync(roster, ct).ConfigureAwait(false);
        if (checks.Any(c => c.Severity == RosterChecks.Error))
        {
            return Failed(checks);
        }

        var now = clock.UtcNow;
        (roster.ReadyAt, roster.ReadyBy) = (now, actor.UserId);
        EmploymentApplier.Bump(roster, now, actor.UserId);
        applier.RaiseFor(RosterEvents.Ready, RosterEvents.AggregateType, roster.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["roster_id"] = roster.Id,
            ["roster_name"] = roster.Name,
            ["period_start"] = Iso(roster.PeriodStart),
            ["period_end"] = Iso(roster.PeriodEnd),
            ["company_id"] = roster.CompanyId,
            ["ready_by"] = actor.UserId,
            ["link"] = $"/time/rosters/{roster.Id}",
        });
        return await SaveAsync(roster, created: false, ct).ConfigureAwait(false);
    }

    private static PeopleResult Failed(IReadOnlyList<RosterCheckMessage> checks) => new(PeopleOutcome.Conflict, ChecksFailed, Extensions: new Dictionary<string, object?>
    {
        ["messages"] = checks.Select(c => new { code = c.Code, severity = c.Severity, employmentId = c.EmploymentId, date = c.Date, detail = c.Detail }).ToList(),
    });

    /// <summary>
    /// One <c>hrm.roster.published</c> per person, in the same transaction as the change: the person's user and the user of the line manager
    /// on the person's first day concerned (R-3814) are the audience (a person without a user link is not notified; R-141). It opens the person's shifts from their first day concerned (G25, line B104), which both may read.
    /// </summary>
    private async Task RaisePublishedAsync(Roster roster, IReadOnlyDictionary<Guid, DateOnly> firstDays, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var ids = firstDays.Keys.ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(ct).ConfigureAwait(false);
        var managers = (await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= roster.PeriodEnd && (a.ValidTo == null || a.ValidTo > roster.PeriodStart))
            .Select(a => new { a.EmploymentId, a.ManagerEmploymentId, a.ValidFrom, a.ValidTo }).ToListAsync(ct).ConfigureAwait(false))
            .Where(a => a.ValidFrom <= firstDays[a.EmploymentId] && (a.ValidTo is null || a.ValidTo > firstDays[a.EmploymentId])).ToList();
        var managerIds = managers.Where(m => m.ManagerEmploymentId is not null).Select(m => m.ManagerEmploymentId!.Value).Distinct().ToList();
        var managerUsers = await db.Set<Employment>().AsNoTracking().Where(e => managerIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.UserRef, ct).ConfigureAwait(false);
        var managerOf = managers.GroupBy(m => m.EmploymentId).ToDictionary(g => g.Key, g => g.First().ManagerEmploymentId);
        foreach (var e in employments.OrderBy(e => e.EmployeeNo, StringComparer.Ordinal))
        {
            Guid? managerUser = managerOf.GetValueOrDefault(e.Id) is { } m ? managerUsers.GetValueOrDefault(m) : null;
            applier.RaiseFor(RosterEvents.Published, RosterEvents.AggregateType, roster.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["roster_id"] = roster.Id,
                ["roster_name"] = roster.Name,
                ["employment_id"] = e.Id,
                ["employee_no"] = e.EmployeeNo,
                ["employee_user_id"] = e.UserRef,
                ["manager_user_id"] = managerUser,
                ["period_start"] = Iso(roster.PeriodStart),
                ["period_end"] = Iso(roster.PeriodEnd),
                ["reason"] = reason ?? string.Empty,
                ["company_id"] = roster.CompanyId,
                ["link"] = $"/me/shifts/{e.Id}/{Iso(firstDays[e.Id])}",
            });
        }
    }

    /// <summary>Gathers what <see cref="RosterChecks"/> needs for a roster and runs it.</summary>
    private async Task<IReadOnlyList<RosterCheckMessage>> RunChecksAsync(Roster roster, CancellationToken ct)
    {
        var lines = await db.Set<RosterLine>().AsNoTracking().Where(l => l.RosterId == roster.Id).ToListAsync(ct).ConfigureAwait(false);
        var ids = lines.Select(l => l.EmploymentId).Distinct().ToList();
        var from = roster.PeriodStart.AddDays(-1);
        var to = roster.PeriodEnd.AddDays(1);
        var other = await db.Set<RosterLine>().AsNoTracking()
            .Where(l => l.RosterId != roster.Id && ids.Contains(l.EmploymentId) && l.WorkDate >= from && l.WorkDate <= to && l.RosterStatus != "archived")
            .ToListAsync(ct).ConfigureAwait(false);
        var shiftIds = lines.Concat(other).Where(l => l.ShiftId is not null).Select(l => l.ShiftId!.Value).Distinct().ToList();
        var shifts = (await db.Set<Shift>().AsNoTracking().Where(s => shiftIds.Contains(s.Id)).ToListAsync(ct).ConfigureAwait(false))
            .Where(s => s.StartTime is not null && s.EndTime is not null)
            .ToDictionary(s => s.Id, s => new ShiftTimes(s.StartTime!.Value, s.EndTime!.Value, s.CrossesMidnight));
        var spans = (await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id, e => new EmploymentSpan(e.JoiningDate, e.SeparationDate));
        var rest = new Dictionary<Guid, PeriodPolicy>();
        foreach (var id in ids)
        {
            var policy = await policies.ReadAsync(id, roster.PeriodStart, roster.PeriodEnd, ct).ConfigureAwait(false);
            if (policy is null)
            {
                continue;
            }

            rest[id] = policy;
        }

        // Before publishing only: a published day of a period locked since then is as it was (G25, R-3782).
        var today = await applier.TodayAsync(roster.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var locked = roster.Status == "draft" ? await LockedDaysAsync(lines.Where(l => l.WorkDate < today).Select(l => (l.EmploymentId, l.WorkDate)), ct).ConfigureAwait(false) : [];
        var findings = RosterChecks.Run(
            roster.PeriodStart,
            roster.PeriodEnd,
            [.. lines.Select(l => new RosterDay(l.EmploymentId, l.WorkDate, l.DayType, l.ShiftId, l.Reason))],
            [.. other.Select(l => new OtherRosterDay(l.RosterId, l.EmploymentId, l.WorkDate, l.DayType, l.ShiftId, l.RosterStatus == "published"))],
            shifts,
            (employment, date) => rest.TryGetValue(employment, out var p) ? p.For(date).MinimumRestMinutes : null,
            spans,
            (employment, date) => rest.TryGetValue(employment, out var p) && p.For(date).IsOff(date),
            (employment, date) => locked.Contains((employment, date)));
        return [.. await NotYoursAsync(roster, lines, today, ct).ConfigureAwait(false), .. findings, .. await OnLeaveAsync(lines, ct).ConfigureAwait(false)];
    }

    /// <summary>People of a draft whom the caller, who may change it, may no longer plan (R-3812): once each, on their first day. Their days are taken out, or somebody plans them who may.</summary>
    private async Task<IEnumerable<RosterCheckMessage>> NotYoursAsync(Roster roster, List<RosterLine> lines, DateOnly today, CancellationToken ct)
    {
        if (roster.Status != "draft" || lines.Count == 0 || !await permissions.HasPermissionAsync(ShiftPermissions.RostersUpdate, ct).ConfigureAwait(false))
        {
            return [];
        }

        var firstDays = lines.GroupBy(l => l.EmploymentId).ToDictionary(g => g.Key, g => g.Min(l => l.WorkDate));
        var mine = await PlannedForAsync(roster.CompanyId, firstDays.Keys, ShiftPermissions.RostersUpdate, ct).ConfigureAwait(false);
        var own = await OwnEmployment.IdsAsync(db, actor.UserId, ct).ConfigureAwait(false); // their own days are somebody else's to plan and no mistake
        var others = firstDays.Keys.Where(id => !mine.ContainsKey(id) && !own.Contains(id)).ToList();
        var gone = await db.Set<Employment>().AsNoTracking().Where(e => others.Contains(e.Id) && e.SeparationDate < today).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false); // who left has a finding of their own
        return others.Except(gone).Order().Select(id => new RosterCheckMessage(RosterChecks.NotYours, RosterChecks.Error, id, firstDays[id]));
    }

    /// <summary>Approved leave on days of the roster (R-3815): one finding for each leave, from its first to its last day in the roster.</summary>
    private async Task<IEnumerable<RosterCheckMessage>> OnLeaveAsync(List<RosterLine> lines, CancellationToken ct)
    {
        if (lines.Count == 0)
        {
            return [];
        }

        var leave = await LeaveOfAsync([.. lines.Select(l => l.EmploymentId).Distinct()], lines.Min(l => l.WorkDate), lines.Max(l => l.WorkDate), ct).ConfigureAwait(false);
        var days = lines.ToLookup(l => l.EmploymentId, l => l.WorkDate);
        return leave.OrderBy(l => l.EmploymentId).ThenBy(l => l.StartDate).Select(l => (Leave: l, Days: days[l.EmploymentId].Where(d => d >= l.StartDate && d <= l.EndDate).ToList())).Where(x => x.Days.Count > 0)
            .Select(x => new RosterCheckMessage(RosterChecks.ApprovedLeave, RosterChecks.Warning, x.Leave.EmploymentId, x.Days.Min(), new Dictionary<string, object?> { ["until"] = x.Days.Max() }));
    }
}
