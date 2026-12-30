using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Application.SelfService;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// The person's own attendance month and day for the phone (slice S1.68a Build item 2, R-1011; FR-HRM-MOB-41, MOB-42, ATT-56, ATT-63, ATT-79, MUX-09). Read only and in one
/// answer per screen: the stored day results (the current row versions), the shift names, the open exceptions, the correction requests and whether a day's period is
/// locked. The employment is the caller's own (<c>user_ref</c> is the token's user), inside the read scope of the day results; another person's is "not found". A punch is
/// shown with its time, direction, source and location result; never its network address or a position (the person's own positions are the S1.64b
/// <c>/my-locations</c> read, which writes the access log).
/// </summary>
internal sealed class MyAttendanceService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    AttendanceSettingReader settings) : IMyAttendanceService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    /// <summary>The fallback of <c>hrm.mobile.attendance_cache_months</c> when the setting cannot be read (the manifest's default).</summary>
    private const int CacheMonthsFallback = 3;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> MonthAsync(Guid? employmentId, string? month, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(AttendanceEnginePermissions.DaysRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (e, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return failure!;
        }

        var today = await applier.TodayAsync(e.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (MyAttendanceRules.Month(month, today) is not { } range)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["month"] = [MyAttendanceRules.MonthInvalid] });
        }

        if (MyAttendanceRules.IsFuture(range.First, today))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["month"] = [MyAttendanceRules.MonthFuture] });
        }

        var (first, last) = range;
        var days = await db.Set<AttendanceDay>().AsNoTracking()
            .Where(d => d.EmploymentId == e.Id && d.WorkDate >= first && d.WorkDate <= last && d.SupersededAt == null)
            .OrderBy(d => d.WorkDate).ToListAsync(cancellationToken).ConfigureAwait(false);
        var shifts = await ShiftNamesAsync(days.Where(d => d.ShiftId != null).Select(d => d.ShiftId!.Value), cancellationToken).ConfigureAwait(false);
        var exceptions = await ExceptionsAsync(e.Id, first, last, cancellationToken).ConfigureAwait(false);
        var requests = await RequestsAsync(e.Id, first, last, cancellationToken).ConfigureAwait(false);
        var locked = await LockedDaysAsync(e.Id, first, last, cancellationToken).ConfigureAwait(false);
        var byDate = days.ToDictionary(d => d.WorkDate);
        var lastShown = last < today ? last : today;
        // Review S1.68 L3: only the days of the employment (from joining, to separation) are listed; a day before joining is not "not worked out yet".
        var firstShown = e.JoiningDate > first ? e.JoiningDate : first;
        if (e.SeparationDate is { } separated && separated < lastShown)
        {
            lastShown = separated;
        }

        var list = new List<object>();
        for (var day = firstShown; day <= lastShown; day = day.AddDays(1))
        {
            byDate.TryGetValue(day, out var row);
            var flags = MyAttendanceRules.Flags(
                exceptions?.Any(x => x.WorkDate == day && x.Status == "open") == true,
                requests?.Any(r => r.WorkDate == day && r.Status == "submitted") == true,
                locked.Contains(day));
            list.Add(new
            {
                date = day,
                // null: the day is not processed yet (no attendance policy, or the job has not run); the phone says so, never "absent".
                result = row?.Result,
                dayType = row?.DayType,
                firstIn = row?.FirstIn,
                lastOut = row?.LastOut,
                workedMinutes = row?.WorkedMinutes,
                lateMinutes = row?.LateMinutes,
                earlyMinutes = row?.EarlyMinutes,
                overtimeMinutes = row?.OvertimeMinutes,
                shift = row?.ShiftId is { } s && shifts.TryGetValue(s, out var shift) ? shift : null,
                flags,
            });
        }

        var cacheMonths = await settings.IntAsync(HrmSettingKeys.HrmMobileAttendanceCacheMonths, e.CompanyId, CacheMonthsFallback, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = e.Id,
            companyId = e.CompanyId,
            month = first.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            from = first,
            to = last,
            today,
            cacheMonths,
            days = list,
            // null when the caller may not read them (the permission of each list is its own).
            exceptions = exceptions?.Select(Exception).ToList(),
            requests = requests?.Select(Request).ToList(),
        });
    }

    public async Task<PeopleResult> DayAsync(Guid? employmentId, DateOnly workDate, CancellationToken cancellationToken)
    {
        var date = workDate;
        if (!await permissions.HasPermissionAsync(AttendanceEnginePermissions.DaysRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (e, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return failure!;
        }

        var row = await db.Set<AttendanceDay>().AsNoTracking().FirstOrDefaultAsync(d => d.EmploymentId == e.Id && d.WorkDate == date && d.SupersededAt == null, cancellationToken).ConfigureAwait(false);
        var shift = row?.ShiftId is { } s ? (await ShiftNamesAsync([s], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(s) : null;
        object? events = null;
        if (await permissions.HasPermissionAsync(AttendancePermissions.EventsRead, cancellationToken).ConfigureAwait(false))
        {
            var query = await scope.ApplyAsync(db.Set<AttendanceEvent>().AsNoTracking().Where(x => x.EmploymentId == e.Id && x.EventDate == date), AttendanceEventAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            events = await query.OrderBy(x => x.EventAt).ThenBy(x => x.Id)
                .Select(x => new
                {
                    id = x.Id, at = x.EventAt, receivedAt = x.ReceivedAt, direction = x.Direction, source = x.Source, duplicate = x.IsDuplicate, correction = x.SupersedesEventId != null,
                    locationResult = x.LocationResult, distanceBand = x.DistanceBand, exception = x.IsException == true,
                    atFieldDuty = db.Set<LocationEvidence>().Any(v => v.EventId == x.Id && v.EventDate == x.EventDate && v.AtFieldDuty),
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var exceptions = await ExceptionsAsync(e.Id, date, date, cancellationToken).ConfigureAwait(false);
        var requests = await RequestsAsync(e.Id, date, date, cancellationToken).ConfigureAwait(false);
        var locked = (await LockedDaysAsync(e.Id, date, date, cancellationToken).ConfigureAwait(false)).Contains(date);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = e.Id,
            companyId = e.CompanyId,
            date,
            locked,
            day = row is null
                ? null
                : new
                {
                    result = row.Result, dayType = row.DayType, firstIn = row.FirstIn, lastOut = row.LastOut, workedMinutes = row.WorkedMinutes, lateMinutes = row.LateMinutes,
                    earlyMinutes = row.EarlyMinutes, overtimeMinutes = row.OvertimeMinutes, shift, processedAt = row.ProcessedAt, explanation = row.Explanation.RootElement,
                },
            events,
            exceptions = exceptions?.Select(Exception).ToList(),
            requests = requests?.Select(Request).ToList(),
        });
    }

    /// <summary>The caller's own employment: the one named (any of their own), else their current one, the primary first (as the portal, S1.26a).</summary>
    private async Task<(Employment? Employment, PeopleResult? Failure)> OwnAsync(Guid? employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        var query = db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == user);
        query = employmentId is { } id && id != Guid.Empty ? query.Where(x => x.Id == id) : query.Where(x => CurrentStatuses.Contains(x.Status));
        var own = await query.OrderByDescending(x => x.IsPrimary).ThenBy(x => x.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (own is null || !await scope.AllowsAsync(new AttendanceDay { CompanyId = own.CompanyId, EmploymentId = own.Id }, AttendanceDayAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return (null, new PeopleResult(PeopleOutcome.NotFound, SelfServiceErrors.NoEmployment));
        }

        return (own, null);
    }

    private async Task<Dictionary<Guid, object>> ShiftNamesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var rows = await db.Set<Shift>().AsNoTracking().Where(s => wanted.Contains(s.Id))
            .Select(s => new { s.Id, s.Code, s.NameI18n, s.StartTime, s.EndTime }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(s => s.Id, s => (object)new { code = s.Code, name = s.NameI18n.RootElement.Clone(), start = s.StartTime, end = s.EndTime });
    }

    private async Task<List<AttendanceException>?> ExceptionsAsync(Guid employmentId, DateOnly first, DateOnly last, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendanceEnginePermissions.ExceptionsRead, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = db.Set<AttendanceException>().AsNoTracking().Where(x => x.EmploymentId == employmentId && x.WorkDate >= first && x.WorkDate <= last);
        query = await scope.ApplyAsync(query, AttendanceExceptionAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        return await query.OrderBy(x => x.WorkDate).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<RegularizationRequest>?> RequestsAsync(Guid employmentId, DateOnly first, DateOnly last, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendanceRequestPermissions.RegularizationRead, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = db.Set<RegularizationRequest>().AsNoTracking().Where(r => r.EmploymentId == employmentId && r.WorkDate >= first && r.WorkDate <= last);
        query = await scope.ApplyAsync(query, RegularizationRequestAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        return await query.OrderBy(r => r.WorkDate).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The days of the range whose attendance period is locked for the person's pay group of that day (the S1.31 rule of <c>IAttendancePeriodLock</c>, for a range at once).</summary>
    private async Task<HashSet<DateOnly>> LockedDaysAsync(Guid employmentId, DateOnly first, DateOnly last, CancellationToken ct)
    {
        var assignments = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= last && (a.ValidTo == null || a.ValidTo > first) && a.PayGroupId != null)
            .Select(a => new { a.ValidFrom, a.ValidTo, a.PayGroupId }).ToListAsync(ct).ConfigureAwait(false);
        var groups = assignments.Select(a => a.PayGroupId!.Value).Distinct().ToList();
        var periods = groups.Count == 0
            ? []
            : await db.Set<AttendancePeriod>().AsNoTracking()
                .Where(p => groups.Contains(p.PayGroupId) && p.Status == "locked" && p.PeriodStart <= last && p.PeriodEnd >= first)
                .Select(p => new { p.PayGroupId, p.PeriodStart, p.PeriodEnd }).ToListAsync(ct).ConfigureAwait(false);
        var closed = await AttendanceClosings.Closed(db, employmentId).Where(c => c.PeriodStart <= last && c.AttendanceClosedThrough >= first)
            .Select(c => new { c.PeriodStart, c.AttendanceClosedThrough }).ToListAsync(ct).ConfigureAwait(false); // G24 (R-3859)
        var locked = new HashSet<DateOnly>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            var d = day;
            var group = assignments.Where(a => a.ValidFrom <= d && (a.ValidTo == null || a.ValidTo > d)).OrderByDescending(a => a.ValidFrom).Select(a => a.PayGroupId).FirstOrDefault();
            if (closed.Exists(c => c.PeriodStart <= d && c.AttendanceClosedThrough >= d) || (group is { } g && periods.Any(p => p.PayGroupId == g && p.PeriodStart <= d && p.PeriodEnd >= d)))
            {
                locked.Add(d);
            }
        }

        return locked;
    }

    private static object Exception(AttendanceException x) => new
    {
        id = x.Id, workDate = x.WorkDate, kind = x.Kind, status = x.Status, location = x.EventId != null, eventId = x.EventId, distanceM = x.DistanceM, review = x.Route,
        decidedAt = x.DecidedAt, instanceId = x.WorkflowInstanceId, rowVersion = x.RowVersion,
    };

    private static object Request(RegularizationRequest r) => new
    {
        id = r.Id, workDate = r.WorkDate, exceptionId = r.ExceptionId, requestedIn = r.RequestedIn, requestedOut = r.RequestedOut, reason = r.Reason, status = r.Status,
        instanceId = r.WorkflowInstanceId, createdAt = r.CreatedAt, updatedAt = r.UpdatedAt, files = r.FileIds.Length,
    };
}
