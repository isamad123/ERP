using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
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
    public Task<PeopleResult> AssignAsync(Guid rosterId, AssignRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return LockedAsync(rosterId, () => AssignLockedAsync(rosterId, request, cancellationToken), cancellationToken);
    }

    private async Task<PeopleResult> AssignLockedAsync(Guid rosterId, AssignRequest request, CancellationToken cancellationToken)
    {
        var (roster, permission, refusal) = await ForPlanningAsync(rosterId, cancellationToken).ConfigureAwait(false);
        if (roster is null)
        {
            return refusal!;
        }

        // People come onto a published roster too, with a reason (G25, line A19): somebody who joins later has a plan as well.
        var published = roster.Status == "published";
        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (published && string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [ReasonRequired];
        }
        else if (reason is { Length: > ReasonLength })
        {
            errors["reason"] = [PersonService.TooLong];
        }

        var from = request.From ?? roster.PeriodStart;
        var to = request.To ?? roster.PeriodEnd;
        if (from < roster.PeriodStart || to > roster.PeriodEnd || to < from)
        {
            errors["from"] = [OutsidePeriod];
        }

        if (request.ShiftId is not { } shiftId)
        {
            errors["shiftId"] = [ShiftRequired];
        }

        var group = request.OrgUnitId is not null || request.GradeId is not null || request.CustomField is not null || request.Everyone == true;
        if ((request.EmploymentIds is null || request.EmploymentIds.Count == 0) && !group)
        {
            errors["employmentIds"] = [TargetRequired];
        }

        if (request.CustomField is { } custom && (string.IsNullOrWhiteSpace(custom.Key) || custom.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array))
        {
            errors["customField"] = [CustomFieldInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var versions = await VersionsOfAsync(shiftId: request.ShiftId!.Value, roster.CompanyId, cancellationToken).ConfigureAwait(false);
        if (versions is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["shiftId"] = [ShiftUnknown] });
        }

        // Nobody plans their own days (R-3239): named among the people it is refused, in a group the caller is left out and the answer says so.
        var own = await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (request.EmploymentIds?.Any(own.Contains) == true)
        {
            return PeopleResult.Forbidden(OwnDays);
        }

        var people = await ResolvePeopleAsync(roster, request, permission, from, to, cancellationToken).ConfigureAwait(false);
        if (people.Error is { } peopleError)
        {
            return peopleError;
        }

        var leftOut = people.Employments.Any(e => own.Contains(e.Id));
        if (leftOut)
        {
            people = people with { Employments = [.. people.Employments.Where(e => !own.Contains(e.Id))] };
        }

        var existing = (await db.Set<RosterLine>().Where(l => l.RosterId == roster.Id && l.WorkDate >= from && l.WorkDate <= to && people.Employments.Select(e => e.Id).Contains(l.EmploymentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(l => (l.EmploymentId, l.WorkDate));
        var now = clock.UtcNow;
        var counts = new Counts { OwnLeftOut = leftOut };
        var ids = people.Employments.Select(e => e.Id).ToList();
        var today = await applier.TodayAsync(roster.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var locked = published ? await LockedDaysAsync(ids.SelectMany(id => DaysOf(from, to < today ? to : today.AddDays(-1)).Select(d => (id, d))), cancellationToken).ConfigureAwait(false) : [];
        var elsewhere = published
            ? (await db.Set<RosterLine>().AsNoTracking().Where(l => l.RosterId != roster.Id && l.RosterStatus == "published" && ids.Contains(l.EmploymentId) && l.WorkDate >= from && l.WorkDate <= to)
                .Select(l => new { l.EmploymentId, l.WorkDate }).ToListAsync(cancellationToken).ConfigureAwait(false)).Select(l => (l.EmploymentId, l.WorkDate)).ToHashSet()
            : [];
        var changed = new List<(Guid Employment, DateOnly Day)>();
        foreach (var employment in people.Employments)
        {
            var policy = request.WeeklyOff == false ? null : await policies.ReadAsync(employment.Id, from, to, cancellationToken).ConfigureAwait(false);
            if (policy is not null && policy.Whole.Error is { } patternError)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["shiftPolicy"] = [patternError] });
            }

            var since = people.Since.GetValueOrDefault(employment.Id, from); // who came into the group later is planned from that day (R-3808)
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (d < employment.JoiningDate || employment.SeparationDate is { } end && d > end)
                {
                    counts.OutsideEmployment++;
                    continue;
                }

                if (d < since)
                {
                    counts.BeforeGroup++;
                    continue;
                }

                var off = policy?.For(d).IsOff(d) ?? false;
                var shift = off ? null : versions.On(d);
                if (!off && (shift is null || !shift.IsActive))
                {
                    counts.ShiftNotInForce++;
                    continue;
                }

                var known = existing.TryGetValue((employment.Id, d), out var line);
                if (known && request.Replace != true)
                {
                    counts.Kept++;
                    continue;
                }

                if (elsewhere.Contains((employment.Id, d)))
                {
                    counts.PlannedElsewhere++;
                    continue;
                }

                if (locked.Contains((employment.Id, d)))
                {
                    counts.LockedDays++;
                    continue;
                }

                changed.Add((employment.Id, d));
                if (known)
                {
                    line!.DayType = off ? DayTypes.WeeklyOff : DayTypes.Working;
                    line.ShiftId = shift?.Id;
                    line.SiteId = off ? null : line.SiteId;
                    line.Reason = published ? reason : null;
                    EmploymentApplier.Bump(line, now, actor.UserId);
                    counts.Replaced++;
                    continue;
                }

                db.Add(NewLine(roster, employment.Id, d, off ? DayTypes.WeeklyOff : DayTypes.Working, shift?.Id, published ? reason : null, now));
                counts.Created++;
            }
        }

        if (published)
        {
            await PublishedChangeAsync(roster, changed, reason, now, today, cancellationToken).ConfigureAwait(false);
        }

        await DaysChangedAsync(roster, counts, changed, now, cancellationToken).ConfigureAwait(false);
        return await SaveSummaryAsync(roster, counts, people.Employments.Count, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> CopyForwardAsync(Guid rosterId, CopyForwardRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return LockedAsync(rosterId, () => CopyLockedAsync(rosterId, request, cancellationToken), cancellationToken); // nobody throws the old roster away or changes it while it is copied
    }

    private async Task<PeopleResult> CopyLockedAsync(Guid rosterId, CopyForwardRequest request, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ShiftPermissions.RostersCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (source, refusal) = await LoadAsync(rosterId, "create", cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return refusal!;
        }

        var (start, proposed) = RosterPeriods.Next(source.PeriodStart, source.PeriodEnd, request.PeriodStart);
        var end = request.PeriodEnd ?? proposed;
        if (start == source.PeriodStart)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["periodStart"] = [PeriodOrder] }); // onto an earlier period is allowed (a template), never onto itself
        }

        if (end < start || end.DayNumber - start.DayNumber >= MaxPeriodDays)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["periodEnd"] = [end < start ? PeriodOrder : PeriodTooLong] });
        }

        var now = clock.UtcNow;
        var copyName = request.Name?.Trim() is { Length: > 0 } given ? given : source.Name + " (copy)";
        var copy = new Roster
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = source.CompanyId,
            OrgUnitId = source.OrgUnitId,
            Name = copyName[..Math.Min(NameLength, copyName.Length)],
            PeriodStart = start,
            PeriodEnd = end,
            Status = "draft",
            CopiedFromRosterId = source.Id,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var lines = await db.Set<RosterLine>().AsNoTracking().Where(l => l.RosterId == source.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = lines.Select(l => l.EmploymentId).Distinct().ToList();
        var employments = await PlannedForAsync(source.CompanyId, ids, ShiftPermissions.RostersCreate, cancellationToken).ConfigureAwait(false); // whoever left the planner's team is not planned by them any more
        var shiftIds = lines.Where(l => l.ShiftId is not null).Select(l => l.ShiftId!.Value).Distinct().ToList();
        var versionsByShift = new Dictionary<Guid, ShiftVersions>();
        foreach (var id in shiftIds)
        {
            versionsByShift[id] = (await VersionsOfAsync(id, source.CompanyId, cancellationToken).ConfigureAwait(false))!;
        }

        var pending = new List<RosterLine>();
        var counts = new Counts();
        var own = await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        foreach (var person in lines.GroupBy(l => l.EmploymentId))
        {
            if (own.Contains(person.Key))
            {
                counts.OwnLeftOut = true; // somebody else adds the caller's own days to the copy (R-3239)
                continue;
            }

            if (!employments.TryGetValue(person.Key, out var employment) || !CurrentStatuses.Contains(employment.Status))
            {
                counts.PeopleLeftOut++;
                continue;
            }

            // The person's usual shift: the one most of their working days used, for days that were off and are now working.
            var usual = person.Where(l => l.ShiftId is not null).GroupBy(l => l.ShiftId!.Value).OrderByDescending(g => g.Count()).Select(g => (Guid?)g.Key).FirstOrDefault();
            var policy = await policies.ReadAsync(person.Key, copy.PeriodStart, copy.PeriodEnd, cancellationToken).ConfigureAwait(false);
            if (policy is not null && policy.Whole.Error is { } patternError)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["shiftPolicy"] = [patternError] });
            }

            // What the person's rule said for the days that are copied: only a day that is not as the rule has it was set by hand (R-3807).
            var ruleThen = person.Any(l => !string.IsNullOrEmpty(l.Reason)) ? await policies.ReadAsync(person.Key, source.PeriodStart, source.PeriodEnd, cancellationToken).ConfigureAwait(false) : null;
            bool ByHand(RosterLine l) => !string.IsNullOrEmpty(l.Reason) && ruleThen?.For(l.WorkDate) is { Pattern: not null } then && then.IsOff(l.WorkDate) != (l.DayType != DayTypes.Working);
            var sourceDays = source.PeriodEnd.DayNumber - source.PeriodStart.DayNumber + 1;
            var byDay = person.Where(l => l.WorkDate >= source.PeriodStart && l.WorkDate <= source.PeriodEnd).ToDictionary(l => l.WorkDate.DayNumber - source.PeriodStart.DayNumber);
            var days = copy.PeriodEnd.DayNumber - copy.PeriodStart.DayNumber + 1;
            for (var i = 0; i < days; i++)
            {
                // A day the new period has more takes the day a week before (R-3784), without the reason somebody gave for that one day. "Joined the team" is the reason of a day that is as the rule has it: such
                // a day follows the rule in the new period and leaves the reason behind.
                var from = RosterPeriods.SourceDay(i, sourceDays);
                if (!byDay.TryGetValue(from, out var line))
                {
                    continue;
                }

                var reason = from == i && ByHand(line) ? line.Reason : null;
                var date = copy.PeriodStart.AddDays(i);
                if (line.DayType == DayTypes.Holiday || date < employment.JoiningDate || employment.SeparationDate is { } last && date > last)
                {
                    counts.Skipped++;
                    continue;
                }

                // A day that follows the weekly-off pattern follows it again in the new period; a day somebody set by hand is copied as it was, with its reason.
                var dayType = line.DayType;
                var shiftId = line.ShiftId ?? usual;
                if (reason is null && policy?.For(date).Pattern is not null)
                {
                    dayType = policy.For(date).IsOff(date) ? DayTypes.WeeklyOff : DayTypes.Working;
                }

                Guid? shiftRow = null;
                if (dayType == DayTypes.Working)
                {
                    var version = shiftId is { } sid && versionsByShift.TryGetValue(sid, out var versions) ? versions.On(date) : null;
                    if (version is null || !version.IsActive)
                    {
                        counts.ShiftNotInForce++;
                        continue;
                    }

                    shiftRow = version.Id;
                }

                pending.Add(NewLine(copy, person.Key, date, dayType, shiftRow, reason, now));
                counts.Created++;
            }
        }

        try
        {
            // The roster first: the foreign key of a line is composite (company, roster), which the model does not order inserts by.
            db.Add(copy);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.AddRange(pending);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refusal(pg);
        }

        var body = View(copy);
        body["lines"] = counts.Created;
        body["skipped"] = counts.Skipped; // days without a plan in the copy: entered as a holiday, or outside the employment
        body["peopleLeftOut"] = counts.PeopleLeftOut; // people the planner may no longer plan, or who left (R-3812)
        body["shiftNotInForce"] = counts.ShiftNotInForce;
        body["ownLeftOut"] = counts.OwnLeftOut;
        return new PeopleResult(PeopleOutcome.Created, Body: body);
    }

    public Task<PeopleResult> ChangeDaysAsync(Guid rosterId, ChangeDaysRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return LockedAsync(rosterId, () => ChangeDaysLockedAsync(rosterId, request, cancellationToken), cancellationToken);
    }

    private async Task<PeopleResult> ChangeDaysLockedAsync(Guid rosterId, ChangeDaysRequest request, CancellationToken cancellationToken)
    {
        var (roster, permission, refusal) = await ForPlanningAsync(rosterId, cancellationToken).ConfigureAwait(false);
        if (roster is null)
        {
            return refusal!;
        }

        var published = roster.Status == "published";
        var changes = request.Changes ?? [];
        if (changes.Count == 0)
        {
            return PeopleResult.Invalid(ChangesRequired);
        }

        if (changes.Count > MaxChanges)
        {
            return PeopleResult.Invalid(TooManyChanges);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var general = request.Reason?.Trim();
        if (general is { Length: > ReasonLength })
        {
            errors["reason"] = [PersonService.TooLong];
        }

        var ids = changes.Where(c => c.EmploymentId is not null).Select(c => c.EmploymentId!.Value).Distinct().ToList();
        if ((await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false)).Overlaps(ids))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Forbidden(OwnDays); // R-3239, a draft and a published roster alike
        }

        var allowed = await PlannedForAsync(roster.CompanyId, ids, permission, cancellationToken).ConfigureAwait(false);
        var existing = (await db.Set<RosterLine>().Where(l => l.RosterId == roster.Id && ids.Contains(l.EmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(l => (l.EmploymentId, l.WorkDate));
        var versions = new Dictionary<Guid, ShiftVersions?>();
        var sites = new Dictionary<Guid, AttendanceSite?>();
        TimeZoneInfo? companyZone = null;
        var now = clock.UtcNow;
        var companyToday = await applier.TodayAsync(roster.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var locked = published
            ? await LockedDaysAsync(changes.Where(c => c.EmploymentId is not null && c.WorkDate < companyToday).Select(c => (c.EmploymentId!.Value, c.WorkDate!.Value)), cancellationToken).ConfigureAwait(false)
            : [];
        var touched = new List<(Guid Employment, DateOnly Day)>();
        var counts = new Counts();
        for (var i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            string Field(string name) => $"changes[{i}].{name}";
            var takesOut = c.Remove == true && !published && c.EmploymentId is { } gone && c.WorkDate is { } goneDay && existing.ContainsKey((gone, goneDay));
            if (c.EmploymentId is not { } employmentId || (!allowed.ContainsKey(employmentId) && !takesOut)) // whoever left the planner's team can still be taken out of the draft (R-3812), nothing else
            {
                errors[Field("employmentId")] = [PeopleUnknown];
                continue;
            }

            // A day that stands outside the roster (made before R-3166) can be taken away, nothing else.
            if (c.WorkDate is not { } date || ((date < roster.PeriodStart || date > roster.PeriodEnd) && !(c.Remove == true && existing.ContainsKey((employmentId, date)))))
            {
                errors[Field("workDate")] = [OutsidePeriod];
                continue;
            }

            var reason = (c.Reason ?? general)?.Trim();
            if (reason is { Length: > ReasonLength })
            {
                errors[Field("reason")] = [PersonService.TooLong];
                continue;
            }

            existing.TryGetValue((employmentId, date), out var line);
            if (c.Remove == true)
            {
                if (published)
                {
                    errors[Field("remove")] = [RemovePublished];
                }
                else if (line is not null)
                {
                    db.Remove(line);
                    existing.Remove((employmentId, date));
                    counts.Removed++;
                }

                continue;
            }

            if (c.DayType is not (DayTypes.Working or DayTypes.WeeklyOff or DayTypes.Holiday))
            {
                errors[Field("dayType")] = [DayTypeInvalid];
                continue;
            }

            if (published && string.IsNullOrEmpty(reason))
            {
                errors[Field("reason")] = [ReasonRequired];
                continue;
            }

            if (locked.Contains((employmentId, date)))
            {
                errors[Field("workDate")] = [PeriodLocked]; // R-3782, FR-XM-26: the way for such a day is the attendance adjustment
                continue;
            }

            Guid? shiftRow = null;
            if (c.DayType == DayTypes.Working)
            {
                if (c.ShiftId is not { } shiftId)
                {
                    errors[Field("shiftId")] = [ShiftRequired];
                    continue;
                }

                if (!versions.TryGetValue(shiftId, out var found))
                {
                    versions[shiftId] = found = await VersionsOfAsync(shiftId, roster.CompanyId, cancellationToken).ConfigureAwait(false);
                }

                if (found is null)
                {
                    errors[Field("shiftId")] = [ShiftUnknown];
                    continue;
                }

                var version = found.On(date);
                if (version is null || !version.IsActive)
                {
                    errors[Field("shiftId")] = [ShiftNotInForce];
                    continue;
                }

                shiftRow = version.Id;
            }
            else if (c.ShiftId is not null)
            {
                errors[Field("shiftId")] = [DayTypeInvalid];
                continue;
            }

            // The day's attendance site (S1.64a, FR-HRM-ATT-28; review S1.64 M4): a working day only, a site of the roster's company the caller may read, in force that day.
            // A change that leaves out siteId keeps the day's site; clearSite removes it; a day off has none.
            if (c.SiteId is not null && c.ClearSite == true)
            {
                errors[Field("siteId")] = [DayTypeInvalid];
                continue;
            }

            var newSite = c.DayType != DayTypes.Working || c.ClearSite == true ? null : c.SiteId ?? line?.SiteId;

            // A published roster's site of a day that has begun never changes (review S1.64 re-check N1, as for sites and boundaries: R-794, R-796): punches of that
            // day may already have been judged by it.
            if (published && c.DayType == DayTypes.Working && newSite != line?.SiteId)
            {
                if (date <= companyToday)
                {
                    errors[Field("siteId")] = [SiteFromTomorrow];
                    continue;
                }
            }

            if (c.SiteId is { } siteId)
            {
                if (c.DayType != DayTypes.Working)
                {
                    errors[Field("siteId")] = [DayTypeInvalid];
                    continue;
                }

                if (!sites.TryGetValue(siteId, out var site))
                {
                    var row = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId && s.CompanyId == roster.CompanyId, cancellationToken).ConfigureAwait(false);
                    sites[siteId] = site = row is not null && await permissions.HasPermissionAsync(SitePermissions.SitesRead, cancellationToken).ConfigureAwait(false)
                        && await scope.AllowsAsync(row, AttendanceSiteAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false) ? row : null;
                }

                if (site is null)
                {
                    errors[Field("siteId")] = [SiteUnknown];
                    continue;
                }

                // The company's start of the day (review S1.64 re-check N2): a temporary site that expires during the day still serves its morning.
                companyZone ??= await applier.ZoneAsync(roster.CompanyId, cancellationToken).ConfigureAwait(false);
                var dayStart = date.ToDateTime(TimeOnly.MinValue);
                if (!SiteRules.InForce(new SiteState(site.Status, site.EffectiveFrom, site.EffectiveTo, site.Temporary, site.ExpiresAt), date,
                        new DateTimeOffset(dayStart, companyZone.GetUtcOffset(dayStart))))
                {
                    errors[Field("siteId")] = [SiteNotInForce];
                    continue;
                }
            }

            if (line is null)
            {
                line = NewLine(roster, employmentId, date, c.DayType, shiftRow, string.IsNullOrEmpty(reason) ? null : reason, now);
                line.SiteId = newSite;
                db.Add(line);
                existing[(employmentId, date)] = line;
                counts.Created++;
            }
            else
            {
                line.DayType = c.DayType;
                line.ShiftId = shiftRow;
                line.SiteId = newSite;
                line.Reason = string.IsNullOrEmpty(reason) ? null : reason;
                EmploymentApplier.Bump(line, now, actor.UserId);
                counts.Replaced++;
            }

            touched.Add((employmentId, date));
        }

        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        if (published)
        {
            await PublishedChangeAsync(roster, touched, general ?? string.Join("; ", changes.Select(c => c.Reason).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct()), now, companyToday, cancellationToken).ConfigureAwait(false);
        }

        await DaysChangedAsync(roster, counts, touched, now, cancellationToken).ConfigureAwait(false);
        return await SaveSummaryAsync(roster, counts, ids.Count, cancellationToken).ConfigureAwait(false);
    }

    private sealed class Counts
    {
        public int Created { get; set; }

        public int Replaced { get; set; }

        public int Kept { get; set; }

        public int Removed { get; set; }

        public int Skipped { get; set; }

        public int OutsideEmployment { get; set; }

        public int ShiftNotInForce { get; set; }

        public bool OwnLeftOut { get; set; }

        /// <summary>People of the old roster who are not in the copy.</summary>
        public int PeopleLeftOut { get; set; }

        /// <summary>Days before the person came into the chosen group.</summary>
        public int BeforeGroup { get; set; }

        /// <summary>Changed days that lie inside approved leave the planner may read (R-3815).</summary>
        public int OnLeave { get; set; }

        /// <summary>Days left out because the attendance of that day is locked (published rosters only).</summary>
        public int LockedDays { get; set; }

        /// <summary>Days left out because another published roster already has them (published rosters only).</summary>
        public int PlannedElsewhere { get; set; }
    }

    private async Task<PeopleResult> SaveSummaryAsync(Roster roster, Counts counts, int people, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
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

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            people,
            created = counts.Created,
            replaced = counts.Replaced,
            kept = counts.Kept,
            removed = counts.Removed,
            outsideEmployment = counts.OutsideEmployment,
            shiftNotInForce = counts.ShiftNotInForce,
            ownLeftOut = counts.OwnLeftOut,
            lockedDays = counts.LockedDays,
            plannedElsewhere = counts.PlannedElsewhere,
            beforeGroup = counts.BeforeGroup,
            onLeave = counts.OnLeave,
            rowVersion = roster.RowVersion,
        });
    }

    private RosterLine NewLine(Roster roster, Guid employmentId, DateOnly date, string dayType, Guid? shiftId, string? reason, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = roster.CompanyId,
        RosterId = roster.Id,
        EmploymentId = employmentId,
        WorkDate = date,
        DayType = dayType,
        ShiftId = shiftId,
        RosterStatus = roster.Status,
        Reason = reason,
        CreatedAt = now,
        CreatedBy = actor.UserId,
        UpdatedAt = now,
        UpdatedBy = actor.UserId,
        RowVersion = 1,
    };

    /// <summary>
    /// The employments of the company among <paramref name="ids"/> the caller may plan for, by id (G25, R-3780): those they may read and for whom the role that gives <paramref name="permission"/> reaches the
    /// person. For a line manager that is the direct team, whatever another role lets them read.
    /// </summary>
    private async Task<Dictionary<Guid, Employment>> PlannedForAsync(Guid company, IReadOnlyCollection<Guid> ids, string permission, CancellationToken ct)
    {
        var query = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && ids.Contains(e.Id)), EmploymentAccess.Scope, permission, Source, ct).ConfigureAwait(false);
        return await query.ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
    }

    /// <summary>The roster to plan on and the right that takes: a draft is changed with "update", a published roster with "amend", an archived one not at all.</summary>
    private async Task<(Roster? Roster, string Permission, PeopleResult? Refusal)> ForPlanningAsync(Guid rosterId, CancellationToken ct)
    {
        var mayUpdate = await permissions.HasPermissionAsync(ShiftPermissions.RostersUpdate, ct).ConfigureAwait(false);
        var mayAmend = await permissions.HasPermissionAsync(ShiftPermissions.RostersAmend, ct).ConfigureAwait(false);
        if (!mayUpdate && !mayAmend)
        {
            return (null, ShiftPermissions.RostersUpdate, PeopleResult.Forbidden());
        }

        var (roster, refusal) = await LoadAsync(rosterId, "read", ct).ConfigureAwait(false);
        if (roster is null)
        {
            return (null, ShiftPermissions.RostersUpdate, refusal);
        }

        var (permission, action, may) = roster.Status == "published" ? (ShiftPermissions.RostersAmend, "amend", mayAmend) : (ShiftPermissions.RostersUpdate, "update", mayUpdate);
        return !may ? (null, permission, PeopleResult.Forbidden())
            : !await scope.AllowsAsync(roster, RosterAccess.Scope, action, Source, ct).ConfigureAwait(false) ? (null, permission, PeopleResult.Forbidden(AccessDeniedException.OutOfScope))
            : roster.Status == "archived" ? (null, permission, PeopleResult.Conflict(Archived))
            : (roster, permission, null);
    }

    /// <summary>
    /// Every change of the days gives the roster a new version (R-3809): whoever read it before neither throws it away nor publishes it unseen. A draft somebody called ready to publish is not ready any more;
    /// whoever planned it says so again (R-3780).
    /// </summary>
    private async Task DaysChangedAsync(Roster roster, Counts counts, List<(Guid Employment, DateOnly Day)> days, DateTimeOffset now, CancellationToken ct)
    {
        if (counts.Created + counts.Replaced + counts.Removed == 0)
        {
            return;
        }

        (roster.ReadyAt, roster.ReadyBy) = (null, null);
        EmploymentApplier.Bump(roster, now, actor.UserId);
        if (days.Count > 0)
        {
            var leave = await LeaveOfAsync([.. days.Select(d => d.Employment).Distinct()], days.Min(d => d.Day), days.Max(d => d.Day), ct).ConfigureAwait(false);
            counts.OnLeave = days.Count(d => leave.Any(l => l.EmploymentId == d.Employment && l.StartDate <= d.Day && l.EndDate >= d.Day));
        }
    }

    /// <summary>Approved leave of these people in the stretch, as far as the caller may read leave requests of them (R-3815): a planner without that right learns of no leave here.</summary>
    private async Task<IReadOnlyList<LeaveRequest>> LeaveOfAsync(IReadOnlyCollection<Guid> people, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (people.Count == 0 || !await permissions.HasPermissionAsync("hrm.leave_requests.read", ct).ConfigureAwait(false))
        {
            return [];
        }

        var rows = db.Set<LeaveRequest>().AsNoTracking().Where(r => people.Contains(r.EmploymentId) && r.Status == "approved" && r.StartDate <= to && r.EndDate >= from);
        return await (await scope.ApplyAsync(rows, LeaveRequestAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ToListAsync(ct).ConfigureAwait(false);
    }

    private static IEnumerable<DateOnly> DaysOf(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            yield return d;
        }
    }

    /// <summary>
    /// Those of the days whose attendance is locked (FR-XM-26), read through the guard of the database: it holds the period until this change is done, so a lock taken meanwhile waits for it.
    /// </summary>
    private async Task<HashSet<(Guid Employment, DateOnly Day)>> LockedDaysAsync(IEnumerable<(Guid Employment, DateOnly Day)> days, CancellationToken ct)
    {
        var all = days.Distinct().ToList();
        if (all.Count == 0)
        {
            return [];
        }

        var (people, dates) = (all.Select(d => d.Employment).ToArray(), all.Select(d => d.Day).ToArray());
        return [.. (await db.Database.SqlQuery<LockedDay>($"""
            select x.employment_id as "EmploymentId", x.work_date as "WorkDate" from unnest({people}, {dates}) as x(employment_id, work_date)
            where hrm.locked_attendance_period(x.employment_id, x.work_date) is not null
            """).ToListAsync(ct).ConfigureAwait(false)).Select(d => (d.EmploymentId, d.WorkDate))];
    }

    private sealed record LockedDay(Guid EmploymentId, DateOnly WorkDate);

    /// <summary>What follows when days of a published roster changed: the people are told once and days that are over are worked out again.</summary>
    private async Task PublishedChangeAsync(Roster roster, List<(Guid Employment, DateOnly Day)> changed, string? reason, DateTimeOffset now, DateOnly today, CancellationToken ct)
    {
        if (changed.Count == 0)
        {
            return;
        }

        await RaisePublishedAsync(roster, changed.GroupBy(c => c.Employment).ToDictionary(g => g.Key, g => g.Min(c => c.Day)), reason, now, ct).ConfigureAwait(false);
        WorkOutAgain(changed, now, today);
    }

    /// <summary>
    /// The days that are over get their result again by the new plan (G25, R-3782, line A21; FR-HRM-ATT-10), in the transaction of the change, with the day after each: a night shift owns punches of the next
    /// morning. The engine itself leaves a locked day and one that has not ended as they are.
    /// </summary>
    private void WorkOutAgain(IEnumerable<(Guid Employment, DateOnly Day)> changed, DateTimeOffset now, DateOnly today)
    {
        foreach (var person in changed.Where(c => c.Day <= today).GroupBy(c => c.Employment))
        {
            foreach (var (first, last) in RosterPeriods.Stretches(person.SelectMany(c => new[] { c.Day, c.Day.AddDays(1) }).Where(d => d <= today), AttendanceEngine.MostDays))
            {
                AttendanceReprocessing.Add(db, person.Key, first, last, "roster_changed", now, actor.UserId);
            }
        }
    }

    /// <summary>The people of an assignment. <c>Since</c>: The day a person came into the chosen group, when that is after the first day of the stretch.</summary>
    private sealed record People(IReadOnlyList<Employment> Employments, IReadOnlyDictionary<Guid, DateOnly> Since, PeopleResult? Error);

    /// <summary>
    /// Resolves the people of an assignment (ruling Q1): the named employments plus, when a group is given, the current employments of the
    /// roster's company that match every group rule on any day of the stretch, from the day they do (R-3808); only people the caller may plan for,
    /// and only those whose employment overlaps the dates.
    /// </summary>
    private async Task<People> ResolvePeopleAsync(Roster roster, AssignRequest request, string permission, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var company = roster.CompanyId;
        var result = new Dictionary<Guid, Employment>();
        var since = new Dictionary<Guid, DateOnly>();
        if (request.EmploymentIds is { Count: > 0 } named)
        {
            var found = await PlannedForAsync(company, [.. named.Distinct()], permission, ct).ConfigureAwait(false);
            if (found.Count != named.Distinct().Count())
            {
                return new People([], since, PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [PeopleUnknown] }));
            }

            foreach (var e in found.Values)
            {
                result[e.Id] = e;
            }
        }

        var unit = request.OrgUnitId ?? (request.Everyone == true || request.GradeId is not null || request.CustomField is not null ? roster.OrgUnitId : null);
        if (request.OrgUnitId is not null || request.GradeId is not null || request.CustomField is not null || request.Everyone == true)
        {
            var assignments = db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.CompanyId == company && a.ValidFrom <= to && (a.ValidTo == null || a.ValidTo > from));

            if (request.GradeId is { } grade)
            {
                assignments = assignments.Where(a => a.GradeId == grade) // a grade or an extra field finds only people whose value the planner may read (G25)
                    .Where((await fields.PlanAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false)).RowsWhere("grade_id", FieldAccessLevel.ReadOnly, coveredOnly: true));
            }

            var members = db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && CurrentStatuses.Contains(e.Status)
                && e.JoiningDate <= to && (e.SeparationDate == null || e.SeparationDate >= from)
                && assignments.Any(a => a.EmploymentId == e.Id));
            if (request.CustomField is { } custom)
            {
                var json = JsonSerializer.Serialize(new Dictionary<string, JsonElement> { [custom.Key!.Trim()] = custom.Value });
                var matching = await db.Database.SqlQuery<Guid>($"select id as \"Value\" from hrm.employments where company_id = {company} and custom @> {json}::jsonb").ToListAsync(ct).ConfigureAwait(false);
                members = members.Where(e => matching.Contains(e.Id))
                    .Where((await fields.PlanAsync(EmploymentAccess.Fields, EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false)).RowsWhere(FieldAccessMap.CustomPrefix + custom.Key!.Trim(), FieldAccessLevel.ReadOnly, coveredOnly: true));
            }

            members = await scope.ApplyActionAsync(members, EmploymentAccess.Scope, permission, Source, ct).ConfigureAwait(false);
            var found = await members.ToListAsync(ct).ConfigureAwait(false);
            var inGroup = await assignments.Where(a => members.Any(e => e.Id == a.EmploymentId)).Select(a => new { a.EmploymentId, a.OrgUnitId, From = a.ValidFrom < from ? from : a.ValidFrom }).ToListAsync(ct).ConfigureAwait(false);
            if (unit is { } root)
            {
                // The sections below the department as they are on the day the person's place begins.
                var units = new Dictionary<DateOnly, IReadOnlySet<Guid>>();
                foreach (var day in request.SubUnits == false ? [] : inGroup.Select(a => a.From).Distinct())
                {
                    units[day] = (await orgs.SubtreesAsync([root], day, ct).ConfigureAwait(false)).GetValueOrDefault(root) ?? new HashSet<Guid>();
                }

                inGroup = [.. inGroup.Where(a => a.OrgUnitId == root || (units.TryGetValue(a.From, out var below) && below.Contains(a.OrgUnitId)))];
            }

            var firstDays = inGroup.GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => g.Min(a => a.From));
            foreach (var e in found.Where(e => firstDays.ContainsKey(e.Id) && !result.ContainsKey(e.Id))) // somebody also chosen by name is planned from the first day
            {
                result[e.Id] = e;
                since[e.Id] = firstDays[e.Id];
            }
        }

        return new People([.. result.Values.Where(e => e.JoiningDate <= to && (e.SeparationDate is null || e.SeparationDate >= from)).OrderBy(e => e.EmployeeNo, StringComparer.Ordinal)], since, null);
    }
}
