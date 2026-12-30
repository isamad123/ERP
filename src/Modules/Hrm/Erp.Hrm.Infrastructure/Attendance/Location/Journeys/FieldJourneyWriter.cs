using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// A checked assignment, ready to write or to hold for a second person (its JSON is the held payload: ids, dates, the rule and the note; no name). <paramref name="BasedOn"/> is the
/// version it replaces, with the row version the maker saw. <paramref name="Maker"/> is set when the system asks for a second person because the assignment has grown (X1, R-3335): whoever made it.
/// </summary>
internal sealed record FieldJourneyPlan(
    Guid SeriesId, Guid CompanyId, Guid? BasedOn, long? BasedOnRowVersion, string TargetKind, IReadOnlyList<Guid> EmploymentIds, JsonElement? Rule, Guid? OrgUnitId, bool IncludeSubUnits,
    DateOnly ValidFrom, DateOnly? ValidTo, string? Note, Guid? Maker = null);

/// <summary>
/// Checks and writes versions of field journey assignments on the context it is given: the caller's own, or the approval's transaction (slice S1.81a, R-1915 to R-1918).
/// </summary>
internal sealed class FieldJourneyWriter(HrmDbContext db, IOrgStructure org, AttendanceSettingReader settings)
{
    private readonly FieldJourneyCoverage _coverage = new(db, org, settings);

    /// <summary>The people a plan names on its first day; the refusal when it names nobody or names <paramref name="maker"/> (R-1917).</summary>
    public async Task<(IReadOnlyList<(Guid Id, Guid? User)> People, PeopleResult? Refusal)> CountAsync(FieldJourneyPlan plan, Guid maker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var rule = plan.Rule is { } json ? JsonDocument.Parse(json.GetRawText()) : null;
        var version = new FieldJourneyVersion(Guid.Empty, FieldJourneyCoverage.RuleOf(plan.TargetKind, rule, plan.OrgUnitId, plan.IncludeSubUnits), plan.EmploymentIds.ToHashSet(),
            plan.ValidFrom, plan.ValidTo, false, maker, null);
        var people = await _coverage.NamedAsync(plan.CompanyId, version, plan.ValidFrom, ct).ConfigureAwait(false);
        if (people.Count == 0)
        {
            return (people, PeopleResult.Invalid(FieldJourneyRules.Nobody));
        }

        return (people, people.Exists(p => p.User == maker) ? PeopleResult.Forbidden(FieldJourneyRules.Own) : null);
    }

    /// <summary>Everybody <paramref name="maker"/> would have assigned with this plan (X1, R-3334): the people it names and those of the other assignments the same person made.</summary>
    public async Task<int> InAllAsync(FieldJourneyPlan plan, IEnumerable<(Guid Id, Guid? User)> named, Guid maker, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var all = await _coverage.AssignedByAsync(plan.CompanyId, maker, today, plan.SeriesId, ct).ConfigureAwait(false);
        all.UnionWith(named.Select(p => p.Id));
        return all.Count;
    }

    /// <summary>Who waits for a second person in a stored version today (X1, R-3335).</summary>
    public async Task<int> WaitingAsync(FieldJourney row, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.ApprovedBy is not null || row.TargetKind == FieldJourneyTargets.Employees || (await _coverage.ReadAsync([row], ct).ConfigureAwait(false)).FirstOrDefault() is not { } version)
        {
            return 0;
        }

        var day = row.ValidFrom > today ? row.ValidFrom : today;
        return (await _coverage.WaitingAsync(row.CompanyId, version, await _coverage.NamedAsync(row.CompanyId, version, day, ct).ConfigureAwait(false), today, ct).ConfigureAwait(false)).Count;
    }

    /// <summary>One assignment of a company is counted and written at a time, so two sent together are not both counted without the other (X1, R-3334).</summary>
    public Task<int> OneAtATimeAsync(Guid company, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.field_journeys:" + company.ToString("D")}, 0))", ct);

    /// <summary>The target's own problems: an employee, unit or id in the rule that is not the company's.</summary>
    public async Task<Dictionary<string, string[]>> TargetAsync(FieldJourneyPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (plan.TargetKind == FieldJourneyTargets.Employees
            && await db.Set<Employment>().CountAsync(e => plan.EmploymentIds.Contains(e.Id) && e.CompanyId == plan.CompanyId && FieldJourneyCoverage.Current.Contains(e.Status), ct).ConfigureAwait(false) != plan.EmploymentIds.Count)
        {
            errors["employmentIds"] = [FieldJourneyRules.EmployeeUnknown];
        }

        if (plan.OrgUnitId is { } unit && !(await org.FindAsync(OrgRecordKind.OrgUnit, [unit], ct).ConfigureAwait(false)).Any(r => r.CompanyId == plan.CompanyId))
        {
            errors["orgUnitId"] = [FieldJourneyRules.UnitUnknown];
        }

        if (plan.Rule is { } json && PolicyRules.Parse(json, PolicyRules.Attributes).Rule is { } rule
            && await SiteApplicabilityService.UnknownIdsAsync(db, org, rule, plan.CompanyId, ct).ConfigureAwait(false) is { } unknown)
        {
            errors["rule"] = [unknown];
        }

        return errors;
    }

    /// <summary>The version a change or an end is about, with the whole series locked; the refusal when it is not the newest one, was changed meanwhile or is over.</summary>
    public async Task<(List<FieldJourney> Series, PeopleResult? Refusal)> LockAsync(Guid id, long? rowVersion, DateOnly today, CancellationToken ct)
    {
        var seriesId = await db.Set<FieldJourney>().AsNoTracking().Where(j => j.Id == id).Select(j => j.SeriesId).FirstAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.field_journeys where series_id = {seriesId} order by version_no for update", ct).ConfigureAwait(false);
        var series = await db.Set<FieldJourney>().Where(j => j.SeriesId == seriesId).OrderBy(j => j.VersionNo).ToListAsync(ct).ConfigureAwait(false);
        var newest = series.FindLast(j => j.WithdrawnAt is null);
        if (newest is null || (newest.ValidTo is { } end && end <= today))
        {
            return (series, PeopleResult.Conflict(FieldJourneyRules.Ended));
        }

        return (series, newest.Id != id || newest.RowVersion != rowVersion ? PeopleResult.Conflict(SiteErrors.Concurrency) : null);
    }

    /// <summary>
    /// Whether any running or planned version of a series names the user (on its first day when it has not started). A change or an end acts on all of them, so such a person neither
    /// changes nor ends the assignment, nor decides about it, whichever version they name (R-1917; review S1.81 M2, R-1994).
    /// </summary>
    public async Task<bool> NamesUserAsync(IEnumerable<FieldJourney> series, Guid user, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        foreach (var row in series.Where(j => j.WithdrawnAt is null && (j.ValidTo is null || j.ValidTo > today)))
        {
            if (await NamesUserAsync(row, user, today, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> NamesUserAsync(FieldJourney row, Guid user, DateOnly today, CancellationToken ct)
    {
        var members = row.TargetKind == FieldJourneyTargets.Employees
            ? await db.Set<FieldJourneyMember>().AsNoTracking().Where(m => m.JourneyId == row.Id).Select(m => m.EmploymentId).ToListAsync(ct).ConfigureAwait(false) : [];
        var version = new FieldJourneyVersion(row.Id, FieldJourneyCoverage.RuleOf(row.TargetKind, row.Rule, row.OrgUnitId, row.IncludeSubUnits), members.ToHashSet(), row.ValidFrom, row.ValidTo, false,
            row.CreatedBy, row.ApprovedBy);
        var named = await _coverage.NamedAsync(row.CompanyId, version, row.ValidFrom > today ? row.ValidFrom : today, ct).ConfigureAwait(false);
        return await OwnEmployment.AnyAsync(db, [.. named.Select(p => p.Id)], user, ct).ConfigureAwait(false);
    }

    /// <summary>Ends what runs and withdraws what has not started, from <paramref name="day"/> on (R-1916). True when something changed.</summary>
    public async Task<bool> StopAsync(IEnumerable<FieldJourney> series, DateOnly day, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        var changed = false;
        foreach (var row in series)
        {
            switch (FieldJourneyRules.EffectOn(row.ValidFrom, row.ValidTo, row.WithdrawnAt is not null, day))
            {
                case FieldJourneyEffect.End:
                    row.ValidTo = day;
                    break;
                case FieldJourneyEffect.Withdraw:
                    (row.WithdrawnAt, row.WithdrawnBy) = (now, actor);
                    break;
                default:
                    continue;
            }

            EmploymentApplier.Bump(row, now, actor);
            changed = true;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false); // before the next version is added: the database refuses two versions of a series on one day
        return changed;
    }

    /// <summary>Writes the plan as the next version of its series (the first of a new one); the caller holds the transaction and has made every check.</summary>
    public async Task<FieldJourney> AddAsync(FieldJourneyPlan plan, IReadOnlyCollection<FieldJourney> series, IReadOnlyCollection<(Guid Id, Guid? User)> people, Guid maker, Guid? approver, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(series);
        var first = series.Count == 0;
        var row = new FieldJourney
        {
            Id = first ? plan.SeriesId : Guid.CreateVersion7(now),
            CompanyId = plan.CompanyId,
            SeriesId = plan.SeriesId,
            VersionNo = first ? 1 : series.Max(j => j.VersionNo) + 1,
            TargetKind = plan.TargetKind,
            Rule = plan.Rule is { } json ? JsonDocument.Parse(json.GetRawText()) : null,
            OrgUnitId = plan.OrgUnitId,
            IncludeSubUnits = plan.IncludeSubUnits,
            PeopleCount = people.Count,
            Note = plan.Note,
            ApprovedBy = approver,
            ApprovedAt = approver is null ? null : now,
            ValidFrom = plan.ValidFrom,
            ValidTo = plan.ValidTo,
            CreatedAt = now,
            CreatedBy = maker,
            UpdatedAt = now,
            UpdatedBy = approver ?? maker,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // X1 (R-3335): a rule or a unit made without a second person keeps who it named, so it can tell them from those who join later.
        var kept = plan.TargetKind == FieldJourneyTargets.Employees ? plan.EmploymentIds : approver is null ? [.. people.Select(p => p.Id)] : [];
        db.AddRange(kept.Select(e => new FieldJourneyMember { Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, JourneyId = row.Id, EmploymentId = e, CreatedAt = now, CreatedBy = maker }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }
}
