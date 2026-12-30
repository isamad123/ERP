using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>
/// The shift an employment works on a day, and why (slice S1.28b Build item 8; FR-HRM-ATT-16, ruling Q6). The day comes from the published
/// roster; with no roster day the weekly off of the <c>shift</c> policy and then the holiday calendar say what the day is. A
/// <c>seasonal_timing</c> policy in force that day (resolved through <see cref="IPolicyResolver"/>, so it applies to its employee group only)
/// changes the shift's times without touching the shift. Nothing is guessed: a day nothing speaks for is <c>none</c>. Holiday handling
/// for pay belongs to day processing (S1.29), which reads this answer.
/// </summary>
internal sealed class EffectiveShiftService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EffectiveShiftReader reader,
    ICurrentActor actor,
    IClock clock,
    EmploymentApplier applier,
    IOrgStructure org) : IEffectiveShiftService, IEffectiveShiftReader
{
    public const string RangeInvalid = "errors.hrm.shift.planned_range";

    /// <summary>The most days one look shows.</summary>
    public const int MostDays = 62;

    private const int UsualDays = 28;
    private static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> EffectiveAsync(Guid employmentId, DateOnly day, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(HolidayPermissions.EffectiveShiftRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, HolidayPermissions.EffectiveShiftRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var answer = await reader.ReadAsync(employmentId, day, cancellationToken).ConfigureAwait(false);
        return answer is null ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: answer);
    }

    public async Task<PeopleResult> PlannedAsync(Guid? employmentId, DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(HolidayPermissions.EffectiveShiftRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var employment = await db.Set<Employment>().AsNoTracking()
            .Where(e => employmentId == null ? e.UserRef == user && Current.Contains(e.Status) : e.Id == employmentId)
            .OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, HolidayPermissions.EffectiveShiftRead, Source, ct).ConfigureAwait(false))
        {
            return employmentId is null ? new PeopleResult(PeopleOutcome.NotFound, SelfServiceErrors.NoEmployment) : PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var from = firstDay ?? today;
        var to = lastDay ?? from.AddDays(UsualDays - 1);
        if (to < from || to.DayNumber - from.DayNumber >= MostDays)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [RangeInvalid] });
        }

        var days = await reader.ReadRangeAsync(employment.Id, from, to, ct).ConfigureAwait(false);
        var sites = await db.Set<RosterLine>().AsNoTracking()
            .Where(l => l.EmploymentId == employment.Id && l.WorkDate >= from && l.WorkDate <= to && l.RosterStatus == "published" && l.SiteId != null)
            .Join(db.Set<AttendanceSite>().AsNoTracking(), l => l.SiteId, s => s.Id, (l, s) => new { l.WorkDate, s.LocationId }).ToDictionaryAsync(l => l.WorkDate, l => l.LocationId, ct).ConfigureAwait(false);
        var names = (await org.FindAsync(OrgRecordKind.Location, [.. sites.Values.Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Name);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            own = employment.UserRef == user,
            today,
            from,
            to,
            days = days.Values.OrderBy(d => d.Date).Select(d => new
            {
                date = d.Date,
                dayType = d.DayType,
                source = d.Source,
                shiftCode = d.ShiftCode,
                shiftName = d.ShiftName,
                start = d.Start,
                end = d.End,
                breakMinutes = d.BreakMinutes,
                crossesMidnight = d.CrossesMidnight,
                season = d.Season?.SeasonName,
                holiday = d.Holiday?.Name,
                place = sites.TryGetValue(d.Date, out var place) ? names.GetValueOrDefault(place) : null,
            }),
        });
    }

    public Task<EffectiveShift?> ReadAsync(Guid employmentId, DateOnly day, CancellationToken cancellationToken) => reader.ReadAsync(employmentId, day, cancellationToken);

    public Task<IReadOnlyDictionary<DateOnly, EffectiveShift>> ReadRangeAsync(Guid employmentId, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken) =>
        reader.ReadRangeAsync(employmentId, firstDay, lastDay, cancellationToken);
}

/// <summary>
/// The answer of <see cref="IEffectiveShiftReader"/> without a permission or scope check (the endpoint's service checks those): used by the
/// endpoint and by day processing (S1.29a, R-158), which builds it on the job's own HR database connection.
/// </summary>
internal sealed class EffectiveShiftReader(
    HrmDbContext db,
    IPolicyResolver resolver,
    IHolidayCalendars calendars,
    AttendanceSettingReader settings) : IEffectiveShiftReader
{
    private readonly ShiftPolicyReader shiftPolicies = new(resolver);

    public async Task<EffectiveShift?> ReadAsync(Guid employmentId, DateOnly day, CancellationToken cancellationToken) =>
        (await ReadRangeAsync(employmentId, day, day, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(day);

    /// <summary>
    /// Every day of a range with one read of each fact (S1.82a, review L6: an early salary run asks for every day left of the month of everybody). One day is a range of one, so both answers come
    /// from the same rules. A policy that is the same on the first and the last day holds in between, as <see cref="ShiftPolicyReader"/> reads a period: one assigned after the first day
    /// and taken back before the last is not seen. That is enough for a projection, whose figures are provisional; what must be exact asks for one day.
    /// </summary>
    public async Task<IReadOnlyDictionary<DateOnly, EffectiveShift>> ReadRangeAsync(Guid employmentId, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        var (from, to) = (firstDay, lastDay);
        var answers = new Dictionary<DateOnly, EffectiveShift>();
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || from > to)
        {
            return answers;
        }

        var holidays = await HolidaysAsync(employment, from, to, cancellationToken).ConfigureAwait(false);
        var lines = (await db.Set<RosterLine>().AsNoTracking().Where(l => l.EmploymentId == employmentId && l.WorkDate >= from && l.WorkDate <= to && l.RosterStatus == "published")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).GroupBy(l => l.WorkDate).ToDictionary(g => g.Key, g => g.First());
        var shiftIds = lines.Values.Where(l => l.DayType == DayTypes.Working && l.ShiftId is not null).Select(l => l.ShiftId!.Value).Distinct().ToList();
        var shifts = shiftIds.Count == 0 ? [] : await db.Set<Shift>().AsNoTracking().Where(s => shiftIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, cancellationToken).ConfigureAwait(false);
        var seasons = new SeasonalPolicies(resolver, employmentId, from, to);
        PeriodPolicy? policy = null;
        var policyRead = false;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var reasons = new List<EffectiveReason>();
            var holiday = holidays.GetValueOrDefault(day);
            if (holiday is not null)
            {
                reasons.Add(new EffectiveReason("hrm.shift.effective.reason.holiday", new Dictionary<string, string> { ["kind"] = holiday.Kind }));
            }

            if (day < employment.JoiningDate || (employment.SeparationDate is { } end && day > end))
            {
                reasons.Insert(0, new EffectiveReason("hrm.shift.effective.reason.outside_employment"));
                answers[day] = Empty(employmentId, day, DayTypes.None, "none", holiday, reasons);
                continue;
            }

            if (lines.TryGetValue(day, out var line))
            {
                if (line.DayType != DayTypes.Working || line.ShiftId is not { } shiftId)
                {
                    reasons.Insert(0, new EffectiveReason("hrm.shift.effective.reason.roster_day", new Dictionary<string, string> { ["dayType"] = line.DayType }));
                    answers[day] = Empty(employmentId, day, line.DayType, "roster", holiday, reasons) with { RosterId = line.RosterId };
                    continue;
                }

                if (shifts.TryGetValue(shiftId, out var shift))
                {
                    reasons.Insert(0, new EffectiveReason("hrm.shift.effective.reason.roster_shift", new Dictionary<string, string> { ["shift"] = shift.Code }));
                    answers[day] = await WithSeasonAsync(employment, day, shift, line.RosterId, holiday, reasons, seasons, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            if (!policyRead)
            {
                (policy, policyRead) = (await shiftPolicies.ReadAsync(employmentId, day, to, cancellationToken).ConfigureAwait(false), true);
            }

            if (policy?.For(day).IsOff(day) == true)
            {
                reasons.Insert(0, new EffectiveReason("hrm.shift.effective.reason.weekly_off_policy", new Dictionary<string, string> { ["policy"] = policy.For(day).PolicyCode ?? string.Empty }));
                answers[day] = Empty(employmentId, day, DayTypes.WeeklyOff, "weekly_off_policy", holiday, reasons);
                continue;
            }

            if (holiday is not null)
            {
                answers[day] = Empty(employmentId, day, DayTypes.Holiday, "holiday_calendar", holiday, reasons);
                continue;
            }

            reasons.Insert(0, new EffectiveReason("hrm.shift.effective.reason.no_roster"));
            answers[day] = Empty(employmentId, day, DayTypes.None, "none", null, reasons);
        }

        return answers;
    }

    /// <summary>The seasonal timing policy of each day asked for: one answer when the first and the last day of the range have the same version, else one a day.</summary>
    private sealed class SeasonalPolicies(IPolicyResolver resolver, Guid employmentId, DateOnly from, DateOnly to)
    {
        private bool _read;
        private bool _same;
        private PolicyResolution? _first;

        public async Task<PolicyResolution?> ForAsync(DateOnly day, CancellationToken ct)
        {
            if (!_read)
            {
                _first = await resolver.ResolveAsync(employmentId, SeasonalTiming.PolicyType, from, ct).ConfigureAwait(false);
                var last = from == to ? _first : await resolver.ResolveAsync(employmentId, SeasonalTiming.PolicyType, to, ct).ConfigureAwait(false);
                _same = _first is not null && last is not null && _first.Outcome == last.Outcome && _first.Policy?.VersionId == last.Policy?.VersionId;
                _read = true;
            }

            return _same || day == from ? _first : await resolver.ResolveAsync(employmentId, SeasonalTiming.PolicyType, day, ct).ConfigureAwait(false);
        }
    }

    private async Task<EffectiveShift> WithSeasonAsync(
        Employment employment, DateOnly date, Shift shift, Guid rosterId, HolidayView? holiday, List<EffectiveReason> reasons, SeasonalPolicies seasons, CancellationToken cancellationToken)
    {
        var segments = ShiftRules.ParseSegments(shift.Segments.RootElement) ?? [];
        var breakMinutes = segments.Where(s => s.Kind == ShiftSegment.Break).Sum(s => ShiftRules.SpanMinutes(s.Start, s.End, s.End <= s.Start));
        var times = new TimingResult(shift.StartTime, shift.EndTime, breakMinutes, shift.CrossesMidnight);
        AppliedSeason? applied = null;

        var resolution = await seasons.ForAsync(date, cancellationToken).ConfigureAwait(false);
        if (resolution?.Policy is { } match)
        {
            var offset = await settings.IntAsync(HrmSettingKeys.HrmAttHijriOffsetDays, employment.CompanyId, 0, cancellationToken).ConfigureAwait(false);
            var method = await settings.TextAsync(HrmSettingKeys.HrmAttHijriMethod, employment.CompanyId, cancellationToken).ConfigureAwait(false);
            var (rules, errors) = SeasonalTiming.Parse(match.Parameters);
            if (errors.Count == 0 && SeasonalTiming.Find(rules, date, HijriDates.ValidOffset(offset) ? offset : 0, method) is { } season)
            {
                times = SeasonalTiming.Apply(season, shift.StartTime, shift.EndTime, shift.CrossesMidnight, breakMinutes);
                applied = new AppliedSeason(match.PolicyId, match.PolicyCode, season.Name, times.Start, times.End, times.BreakMinutes, season.ShortenPercent);
                reasons.Insert(1, new EffectiveReason("hrm.shift.effective.reason.seasonal", new Dictionary<string, string>
                {
                    ["policy"] = match.PolicyCode,
                    ["season"] = season.Name,
                    ["start"] = times.Start?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["end"] = times.End?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
                }));
            }
        }

        var name = shift.NameI18n.RootElement.ValueKind == JsonValueKind.Object
            ? shift.NameI18n.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];
        return new EffectiveShift(employment.Id, date, DayTypes.Working, "roster", rosterId, shift.Id, shift.Code, name, shift.ShiftType, times.Start, times.End,
            times.BreakMinutes, times.CrossesMidnight, shift.StartTime, shift.EndTime, applied, holiday, reasons);
    }

    private static EffectiveShift Empty(Guid employmentId, DateOnly date, string dayType, string source, HolidayView? holiday, List<EffectiveReason> reasons) =>
        new(employmentId, date, dayType, source, null, null, null, null, null, null, null, null, false, null, null, null, holiday, reasons);

    /// <summary>The holiday of each day in the employment's calendar that applies to the employee: a mandatory one, or an optional one the employee chose.</summary>
    private async Task<Dictionary<DateOnly, HolidayView>> HolidaysAsync(Employment employment, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var assignments = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= to && (a.ValidTo == null || a.ValidTo > from))
            .Select(a => new { a.LocationId, a.ValidFrom, a.ValidTo }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<DateOnly, HolidayView>();
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays);
        (int Offset, string? Method)? hijri = null;
        foreach (var place in days.GroupBy(d => assignments.FirstOrDefault(a => a.ValidFrom <= d && (a.ValidTo == null || a.ValidTo > d))?.LocationId))
        {
            if (await calendars.CalendarOfAsync(employment.CompanyId, place.Key, cancellationToken).ConfigureAwait(false) is not { } calendar)
            {
                continue;
            }

            var mine = place.ToHashSet();
            foreach (var h in (await calendars.HolidaysAsync(calendar, mine.Min(), mine.Max(), cancellationToken).ConfigureAwait(false)).Where(h => mine.Contains(h.Date)))
            {
                var optional = string.Equals(h.Kind, HolidayService.OptionalKind, StringComparison.Ordinal);
                if (result.ContainsKey(h.Date) || (optional
                    && !await db.Set<OptionalHolidayChoice>().AsNoTracking().AnyAsync(c => c.EmploymentId == employment.Id && c.HolidayId == h.Id, cancellationToken).ConfigureAwait(false)))
                {
                    continue;
                }

                hijri ??= (await settings.IntAsync(HrmSettingKeys.HrmAttHijriOffsetDays, employment.CompanyId, 0, cancellationToken).ConfigureAwait(false),
                    await settings.TextAsync(HrmSettingKeys.HrmAttHijriMethod, employment.CompanyId, cancellationToken).ConfigureAwait(false));
                result[h.Date] = HolidayService.View(h, HijriDates.ValidOffset(hijri.Value.Offset) ? hijri.Value.Offset : 0, hijri.Value.Method);
            }
        }

        return result;
    }
}
