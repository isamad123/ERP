using System.Linq.Expressions;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// Opens a session at a check-in on the person's own phone (slice S1.81b, CR-199 Part B; R-1937), inside the punch's transaction: the punch and its session are saved together or not at all.
/// Every condition of the company, the assignment, the consent and the day is asked here, as it stood at the check-in and as it stands now; when one is missing the punch is an ordinary punch and
/// nothing is recorded. So a check-in the phone held from a time the company did not record opens nothing, also when it arrives after the switch is on again (R-2150).
/// </summary>
internal sealed class TrailSessions(HrmDbContext db, TrailGate gate, IOrgStructure org, EmploymentApplier applier, IEffectiveShiftReader shifts, IApprovedLeaveDays leave)
{
    /// <summary>The session the check-in opened or that already runs on this phone; null when nothing is recorded.</summary>
    public async Task<TrailSession?> OpenAsync(Employment person, Guid checkInEvent, DateOnly day, DateTimeOffset at, Guid deviceId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var company = await gate.StateAsync(person.CompanyId, ct).ConfigureAwait(false);
        if (!company.Records || !(await gate.OnAsync(person.CompanyId, at, at, ct).ConfigureAwait(false)).Any(s => s.Holds(at))
            || await TrailRows.PolicyAtAsync(db, person.CompanyId, at, ct).ConfigureAwait(false) is not { } policy)
        {
            return null;
        }

        var rules = TrailRows.Recording(policy);
        var zone = await applier.ZoneAsync(person.CompanyId, ct).ConfigureAwait(false);
        var covering = (await new TrailCoverage(db, org).OfAsync(person, day, zone, ct).ConfigureAwait(false)).Where(c => c.Span.Holds(at)).OrderByDescending(c => c.Span.To).ToList();
        var notices = await TrailRows.NoticesAsync(db, person.CompanyId, ct).ConfigureAwait(false);
        var decisions = await TrailRows.DecisionsAsync(db, person.Id, ct).ConfigureAwait(false);
        if (covering.Count == 0 || !TrailRules.Consent(notices, decisions, await TrailRows.AskedAgainAsync(db, person.CompanyId, ct).ConfigureAwait(false)).Any(s => s.Holds(at)))
        {
            return null;
        }

        if (await RunningAsync(person.Id, deviceId, at, now, actor, ct).ConfigureAwait(false) is { Decided: true } running)
        {
            return running.Session;
        }

        var (dayType, shiftEnd, governing) = await ShiftAsync(person.Id, day, at, zone, ct).ConfigureAwait(false);
        var away = (await leave.ForAsync(person.Id, governing, governing, ct).ConfigureAwait(false)).Count > 0;
        var earlier = await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == person.Id && s.SessionDate == day).Select(s => new { s.OpenedAt, s.ClosedAt, s.MustCloseAt }).ToListAsync(ct).ConfigureAwait(false);
        var recorded = earlier.Aggregate(TimeSpan.Zero, (sum, s) => sum + ((s.ClosedAt ?? s.MustCloseAt) - s.OpenedAt));
        var opening = TrailRules.Opening(at, dayType, away, shiftEnd, rules, recorded, covering[0].Span.To);
        if (!opening.Opens)
        {
            return null;
        }

        var session = new TrailSession
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = person.CompanyId,
            EmploymentId = person.Id,
            DeviceId = deviceId,
            AssignmentId = covering[0].Version.Id,
            PolicyId = policy.Id,
            NoticeVersion = decisions.FindLast(d => d.Decision == TrailDecisions.Accepted && d.At <= at).Version,
            SessionDate = day,
            CheckInEventId = checkInEvent,
            OpenedAt = at,
            MustCloseAt = opening.MustCloseAt,
            MustCloseReason = opening.MustCloseReason,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
        };
        db.Add(session);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // A check-in that arrives late may find the check-out already there (a reader at the gate, another phone): the session is only what lies between them.
        var last = DateOnly.FromDateTime(opening.MustCloseAt.UtcDateTime).AddDays(1);
        var left = await db.Set<AttendanceEvent>().AsNoTracking()
            .Where(e => e.EmploymentId == person.Id && e.EventDate >= day.AddDays(-1) && e.EventDate <= last && e.Direction == AttendanceDirections.Out && !e.IsDuplicate && e.EventAt > at && e.EventAt < opening.MustCloseAt
                && !db.Set<AttendanceEvent>().Any(s => s.SupersedesEventId == e.Id))
            .OrderBy(e => e.EventAt).Select(e => (DateTimeOffset?)e.EventAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (left is { } checkedOut)
        {
            await TrailEnding.CloseAsync(db, s => s.Id == session.Id, checkedOut, TrailEnds.CheckOut, now, actor, ct).ConfigureAwait(false);
        }

        return await db.Set<TrailSession>().AsNoTracking().FirstAsync(s => s.Id == session.Id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What an earlier session means for this check-in: one still running on this phone goes on; one past its latest end is closed there as forgotten; one of another phone ends now; a check-in
    /// from before a session that is already known opens nothing.
    /// </summary>
    private async Task<(bool Decided, TrailSession? Session)?> RunningAsync(Guid employmentId, Guid deviceId, DateTimeOffset at, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var known = await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == employmentId && (s.ClosedAt == null || s.ClosedAt > at)).ToListAsync(ct).ConfigureAwait(false);
        if (known.Exists(s => s.OpenedAt >= at || s.ClosedAt is not null))
        {
            return (true, null);
        }

        foreach (var open in known)
        {
            if (at < open.MustCloseAt && open.DeviceId == deviceId)
            {
                return (true, open);
            }

            await TrailEnding.CloseAsync(db, s => s.Id == open.Id, at, TrailEnds.DeviceEnded, now, actor, ct, forgotten: true).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>The day's kind and the end of the shift the check-in belongs to: the shift of the day before when it runs past midnight and has not ended yet.</summary>
    private async Task<(string DayType, DateTimeOffset? End, DateOnly Day)> ShiftAsync(Guid employmentId, DateOnly day, DateTimeOffset at, TimeZoneInfo zone, CancellationToken ct)
    {
        var before = day.AddDays(-1);
        if (await shifts.ReadAsync(employmentId, before, ct).ConfigureAwait(false) is { DayType: "working", CrossesMidnight: true, End: { } nightEnd } night && at < TrailRules.At(day, nightEnd, zone))
        {
            return (night.DayType, TrailRules.At(day, nightEnd, zone), before);
        }

        var shift = await shifts.ReadAsync(employmentId, day, ct).ConfigureAwait(false);
        return shift?.End is { } end ? (shift.DayType, TrailRules.At(shift.CrossesMidnight ? day.AddDays(1) : day, end, zone), day) : (shift?.DayType ?? "none", null, day);
    }
}

/// <summary>
/// Ends sessions (R-1937), on the context and transaction given, without any service of its own, so every place that learns of an end can call it: the event store at a check-out from any
/// source, the consent, the assignments, the phone's events, the daily job. An end only moves earlier (the database holds the same rule); positions stored after it, or inside a break the
/// server learns of later, are cleared at once (R-1938). No position is read or written to a log.
/// </summary>
internal static class TrailEnding
{
    /// <summary>After every capture time there is.</summary>
    private static readonly DateTimeOffset Never = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Ends the sessions that match and had not ended at <paramref name="at"/>; one whose latest end came first ends there, for that reason. Answers how many ended.
    /// </summary>
    public static async Task<int> CloseAsync(HrmDbContext db, Expression<Func<TrailSession, bool>> which, DateTimeOffset at, string reason, DateTimeOffset now, Guid actor, CancellationToken ct,
        bool forgotten = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        var found = await db.Set<TrailSession>().AsNoTracking().Where(which).Where(s => s.OpenedAt <= at && (s.ClosedAt == null || s.ClosedAt > at))
            .Select(s => new { s.Id, s.SessionDate, s.MustCloseAt, s.MustCloseReason }).ToListAsync(ct).ConfigureAwait(false);
        var ended = 0;
        foreach (var s in found)
        {
            var (end, why, late) = at >= s.MustCloseAt ? (s.MustCloseAt, s.MustCloseReason, forgotten && s.MustCloseReason != TrailEnds.AssignmentEnded) : (at, reason, false);
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                update hrm.trail_sessions set closed_at = {end}, close_reason = {why}, forgotten = {late}, updated_at = {now}, updated_by = {actor}, row_version = row_version + 1
                where id = {s.Id} and (closed_at is null or closed_at > {end})
                """, ct).ConfigureAwait(false);
            if (changed > 0)
            {
                ended++;
                await ClearAsync(db, s.Id, s.SessionDate, end, Never, now, ct).ConfigureAwait(false);
            }
        }

        return ended;
    }

    /// <summary>
    /// A counted punch of any source (R-1937, R-1939): a check-out ends the session it falls into; a break punch clears what was stored inside the break. A check-in is not handled here: only the
    /// phone's own opens a session.
    /// </summary>
    public static async Task OnPunchAsync(HrmDbContext db, Guid employmentId, string direction, DateTimeOffset at, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (direction == AttendanceDirections.Out)
        {
            await CloseAsync(db, s => s.EmploymentId == employmentId, at, TrailEnds.CheckOut, now, actor, ct).ConfigureAwait(false);
        }
        else if (direction is AttendanceDirections.BreakOut or AttendanceDirections.BreakIn)
        {
            foreach (var session in await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == employmentId && s.OpenedAt <= at && (s.ClosedAt ?? s.MustCloseAt) > at && s.PointsCount > 0)
                .ToListAsync(ct).ConfigureAwait(false))
            {
                foreach (var pause in await TrailRows.BreaksAsync(db, session, ct).ConfigureAwait(false))
                {
                    await ClearAsync(db, session.Id, session.SessionDate, pause.From, pause.To, now, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Leave approved for a day whose trail runs (R-2154): it ends now, because leave is never recorded. What was recorded before stays: the person was at work.</summary>
    public static Task OnLeaveAsync(HrmDbContext db, Guid employmentId, IReadOnlyCollection<DateOnly> days, DateTimeOffset now, Guid actor, CancellationToken ct) =>
        CloseAsync(db, s => s.EmploymentId == employmentId && days.Contains(s.SessionDate) && s.ClosedAt == null, now, TrailEnds.Leave, now, actor, ct);

    /// <summary>Clears the positions of a session captured from <paramref name="from"/> until before <paramref name="to"/> and takes them off its count.</summary>
    internal static async Task ClearAsync(HrmDbContext db, Guid sessionId, DateOnly day, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, CancellationToken ct)
    {
        var cleared = await db.Database.ExecuteSqlInterpolatedAsync($"""
            update hrm.trail_points set position = null, purged_at = {now}, purge_reason = 'after_end'
            where session_id = {sessionId} and session_date = {day} and captured_at >= {from} and captured_at < {to} and position is not null
            """, ct).ConfigureAwait(false);
        if (cleared > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.trail_sessions set points_count = greatest(points_count - {cleared}, 0) where id = {sessionId}", ct).ConfigureAwait(false);
        }
    }
}
