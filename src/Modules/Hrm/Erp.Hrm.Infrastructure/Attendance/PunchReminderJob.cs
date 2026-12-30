using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// The job <c>hrm.attendance_punch_reminders</c> (part G12, R-3649 as ruled; FR-HRM-NTF-02, NTF-10): a person with a rostered shift and no check-in some minutes after it started,
/// or checked in with no check-out some minutes after it ended, is reminded once. Both times are the company's settings and 0 (the start) sends nothing. Only the person is told.
/// Nothing is sent on a weekly off, a holiday, a day of approved leave or outside duty, without a published roster day, or for a flexible shift. Punches that have not reached the
/// server yet (a device or phone not yet synchronised) cannot be seen, so the texts say "we have not received".
/// </summary>
internal sealed class PunchReminderJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.attendance_punch_reminders";

    public const string CheckInEvent = "hrm.attendance.checkin_reminder";

    public const string CheckOutEvent = "hrm.attendance.checkout_reminder";

    /// <summary>A check-out reminder that could not be sent in this long after its time is not sent at all.</summary>
    private const int LateLimitMinutes = 120;

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var services = job.Services;
        var context = new Documents.DocumentJobContext(job, clock);
        var told = 0;
        await job.CommitChunkAsync(async (connection, transaction, ct) =>
        {
            told = 0;
            await using var db = await AttendanceEngine.OnAsync(services, connection, transaction, ct).ConfigureAwait(false);
            var settings = new AttendanceSettingReader(context.Settings);
            var applier = new EmploymentApplier(db, context.Settings, PolicyResolver.For(db, services));
            var today = DateOnly.FromDateTime(context.Now.UtcDateTime);
            var companies = await db.Set<RosterLine>().AsNoTracking().Where(l => l.WorkDate >= today.AddDays(-2) && l.WorkDate <= today.AddDays(1) && l.DayType == DayPlan.Working && l.ShiftId != null)
                .Select(l => l.CompanyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
            foreach (var company in companies)
            {
                var checkIn = await settings.IntAsync(HrmSettingKeys.HrmAttCheckinReminderMinutes, company, 0, ct).ConfigureAwait(false);
                var checkOut = await settings.IntAsync(HrmSettingKeys.HrmAttCheckoutReminderMinutes, company, 0, ct).ConfigureAwait(false);
                if (checkIn > 0 || checkOut > 0)
                {
                    told += await CompanyAsync(db, services, applier, company, checkIn, checkOut, context, ct).ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, null, null, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"check-in and check-out reminders: {told}", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> CompanyAsync(HrmDbContext db, IServiceProvider services, EmploymentApplier applier, Guid company, int checkIn, int checkOut,
        Documents.DocumentJobContext context, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        var now = TimeZoneInfo.ConvertTime(context.Now, zone).DateTime;
        var today = DateOnly.FromDateTime(now);
        var yesterday = today.AddDays(-1); // a night shift, or a shift that ends late

        var candidates = await (from l in db.Set<RosterLine>().AsNoTracking()
                                join e in db.Set<Employment>().AsNoTracking() on l.EmploymentId equals e.Id
                                where l.CompanyId == company && l.WorkDate >= yesterday && l.WorkDate <= today && l.DayType == DayPlan.Working && l.ShiftId != null
                                      && (e.Status == "active" || e.Status == "on_notice") && e.UserRef != null
                                select new { l.EmploymentId, l.WorkDate, User = e.UserRef!.Value }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var ids = candidates.Select(c => c.EmploymentId).Distinct().ToList();
        var events = (await db.Set<AttendanceEvent>().AsNoTracking().Where(x => ids.Contains(x.EmploymentId) && x.EventDate >= yesterday && x.EventDate <= today.AddDays(1))
            .Select(x => new { x.EmploymentId, Punch = new DayPunch(x.Id, x.EventAt, x.Direction, x.IsDuplicate, x.SupersedesEventId) }).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.EmploymentId, x => x.Punch);
        var since = context.Now.AddDays(-3);
        var sent = (await db.Set<OutboxMessage>().AsNoTracking().Where(m => (m.EventType == CheckInEvent || m.EventType == CheckOutEvent) && ids.Contains(m.AggregateId) && m.OccurredAt > since)
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(m => (m.AggregateId, m.EventType, Date: m.Payload.RootElement.TryGetProperty("workDate", out var d) ? d.GetString() : null)).ToHashSet();

        var reader = new EffectiveShiftReader(db, PolicyResolver.For(db, services), services.GetRequiredService<IHolidayCalendars>(), new AttendanceSettingReader(context.Settings));
        var policies = new AttendancePolicyReader(db, PolicyResolver.For(db, services));
        var shifts = new Dictionary<Guid, Shift>();
        var told = 0;
        foreach (var c in candidates)
        {
            var day = c.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var inDue = checkIn > 0 && !sent.Contains((c.EmploymentId, CheckInEvent, day));
            var outDue = checkOut > 0 && !sent.Contains((c.EmploymentId, CheckOutEvent, day));
            if (!inDue && !outDue)
            {
                continue;
            }

            var answer = await reader.ReadAsync(c.EmploymentId, c.WorkDate, ct).ConfigureAwait(false);
            if (answer is not { Source: "roster", DayType: DayPlan.Working, ShiftId: { } shiftId, Holiday: null } || answer.ShiftType == "flexible")
            {
                continue;
            }

            if (!shifts.TryGetValue(shiftId, out var row))
            {
                shifts[shiftId] = row = await db.Set<Shift>().AsNoTracking().FirstAsync(s => s.Id == shiftId, ct).ConfigureAwait(false);
            }

            if (AttendanceDayProcessor.PlanOf(answer, shifts).Shift is not { } shift)
            {
                continue;
            }

            var (start, end) = DayRules.ShiftTimes(c.WorkDate, shift);
            var inTime = inDue && now >= start.AddMinutes(checkIn) && now < end;
            var outTime = outDue && now >= end.AddMinutes(checkOut) && now < end.AddMinutes(checkOut + LateLimitMinutes);
            if (!inTime && !outTime)
            {
                continue;
            }

            // Without an attendance policy the day is not judged at all, so nobody is reminded of it (no default window).
            if ((await policies.AtAsync(c.EmploymentId, c.WorkDate, row.PolicyId, ct).ConfigureAwait(false)).Policy is not { } policy)
            {
                continue;
            }

            var from = start.AddMinutes(-policy.ShiftWindowMinutes);
            var punches = events[c.EmploymentId].Where(p => !p.IsDuplicate)
                .Select(p => (Punch: p, Local: TimeZoneInfo.ConvertTime(p.At, zone).DateTime)).Where(p => p.Local >= from && p.Local <= now).OrderBy(p => p.Local).ToList();
            var kind = inTime && punches.Count == 0 ? CheckInEvent
                : outTime && punches.Count > 0 && punches[^1].Punch.Direction != "out" ? CheckOutEvent
                : null;
            if (kind is null
                || (await services.GetRequiredService<IApprovedLeaveDays>().ForAsync(c.EmploymentId, c.WorkDate, c.WorkDate, ct).ConfigureAwait(false)).Count > 0
                || (await services.GetRequiredService<IApprovedDutyDays>().ForAsync(c.EmploymentId, c.WorkDate, c.WorkDate, ct).ConfigureAwait(false)).Count > 0)
            {
                continue;
            }

            applier.RaiseFor(kind, "hrm.employment", c.EmploymentId, context.Now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["userId"] = c.User,
                ["companyId"] = company,
                ["workDate"] = day,
                ["link"] = "/time/attendance",
            });
            told++;
        }

        return told;
    }
}
